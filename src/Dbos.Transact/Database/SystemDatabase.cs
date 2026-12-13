using System.Data.Common;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Database;

/// <summary>
/// Abstract base for DBOS system-table access. Handles connection lifecycle, retry
/// logic, and public API orchestration. Dialect-specific SQL lives in
/// <c>PostgresSystemDatabase</c> and <c>SqliteSystemDatabase</c>.
/// Port of Java's <c>SystemDatabase</c>.
/// </summary>
public abstract class SystemDatabase : IAsyncDisposable
{
    internal const int MaxRetries = 3;
    private const long BaseRetryDelayMs = 100;

    // Polling interval for AwaitWorkflowResultAsync — matches Java's getResultPollingIntervalMs.
    internal static readonly TimeSpan AwaitPollInterval = TimeSpan.FromMilliseconds(1000);

    /// <summary>
    /// The clock that the wait for a workflow's result waits on between its reads (<see cref="AwaitPollInterval" />).
    /// The system clock; a test sets a clock it moves itself, so no wait test sleeps.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Test seam: runs once per child start, before its first transaction (its function ID is taken, nothing is read or
    /// written yet).
    /// </summary>
    internal Func<CancellationToken, Task>? ChildStartBeforeTransaction { get; set; }

    /// <summary>
    /// Test seam: runs inside a child start's transaction, after both writes and before the commit. A throw rolls the
    /// start back.
    /// </summary>
    internal Func<CancellationToken, Task>? ChildStartBeforeCommit { get; set; }

    /// <summary>
    /// Test seam: runs after a child start's commit, inside the retried operation: a retryable throw plays a commit
    /// whose acknowledgement was lost.
    /// </summary>
    internal Func<CancellationToken, Task>? ChildStartAfterCommit { get; set; }

    /// <summary>
    /// Test seam: runs inside a child start's transaction before each attempt to insert the child (with the attempt's
    /// number, from 1).
    /// </summary>
    internal Func<int, CancellationToken, Task>? ChildStartBeforeInsert { get; set; }

    /// <summary>
    /// Test seam: runs inside a child start's transaction after each attempt to insert the child, before the reads that
    /// tell what kept it out (with the attempt's number, from 1).
    /// </summary>
    internal Func<int, CancellationToken, Task>? ChildStartAfterInsert { get; set; }

    /// <summary>
    /// Test seam: runs before each write of a recorded wait, outside its transaction, with the wait's function ID
    /// (issue #109; the recorded wait calls it).
    /// </summary>
    internal Func<int, CancellationToken, Task>? WaitRecordBeforeWrite { get; set; }

    /// <summary>
    /// Test seam: runs after a recorded wait's write committed, inside the retried operation: a retryable throw plays a
    /// write whose reply was lost (issue #109; the recorded wait calls it).
    /// </summary>
    internal Func<CancellationToken, Task>? WaitRecordAfterWrite { get; set; }

    /// <summary>
    /// Test seam: runs when a recorded wait finds its parent past the parent's deadline, before it cancels the parent
    /// (issue #109; the recorded wait calls it).
    /// </summary>
    internal Func<CancellationToken, Task>? WaitBeforeDeadlineCancel { get; set; }

    protected abstract WorkflowDao WorkflowDao { get; }
    protected abstract StepsDao StepsDao { get; }
    protected abstract QueuesDao QueuesDao { get; }
    protected abstract NotificationsDao NotificationsDao { get; }
    protected abstract SchedulesDao SchedulesDao { get; }
    protected abstract StreamsDao StreamsDao { get; }
    protected abstract EventDispatchKvDao EventDispatchKvDao { get; }

    /// <summary>Opens and returns a fresh connection to the underlying database.</summary>
    protected abstract Task<DbConnection> OpenConnectionAsync(CancellationToken ct);

    public abstract Task StartAsync(CancellationToken ct = default);
    public abstract ValueTask DisposeAsync();

    /// <summary>
    /// Attempts to acquire an advisory lock used by <c>SchedulerService</c> to elect a single
    /// leader across multiple executor processes. Returns a disposable that releases the lock
    /// on disposal, or <c>null</c> if another holder already has it.
    ///
    /// Postgres uses session-scoped <c>pg_try_advisory_lock</c>. SQLite always returns a
    /// no-op holder (single-host SQLite deployments do not need cross-process election;
    /// see <c>concepts/scheduler-leadership-and-cron</c>).
    /// </summary>
    public abstract Task<IAsyncDisposable?> TryAcquireSchedulerLeaderLockAsync(string key, CancellationToken ct = default);

    // ── Workflow ──────────────────────────────────────────────────────────

    public Task<WorkflowInitResult> InitWorkflowStatusAsync(
        WorkflowStatusInternal initStatus,
        int maxRetries,
        bool isRecoveryRequest,
        bool isDequeuedRequest,
        CancellationToken ct = default) =>
        DbRetryAsync(
            c => WorkflowDao.InitWorkflowStatusAsync(initStatus, maxRetries, isRecoveryRequest, isDequeuedRequest, c),
            ct);

    /// <summary>
    /// Starts a child workflow of <paramref name="parent" /> and records the start in it, in one transaction (see
    /// <see cref="WorkflowDao.StartChildWorkflowAsync" />). A retryable fault, also one after the commit (a lost
    /// acknowledgement), runs the whole start again with the same <paramref name="ownerXid" />: the retry finds its own
    /// committed start and returns it as one this call runs.
    /// </summary>
    public Task<ChildStartResult> StartChildWorkflowAsync(
        WorkflowStatusInternal initStatus,
        ChildStartParent parent,
        string ownerXid,
        CancellationToken ct = default)
    {
        return ChildStartBeforeTransaction is { } beforeTransaction ? HeldAsync(beforeTransaction) : StartAsync();

        async Task<ChildStartResult> HeldAsync(Func<CancellationToken, Task> hold)
        {
            await hold(ct).ConfigureAwait(false);
            return await StartAsync().ConfigureAwait(false);
        }

        Task<ChildStartResult> StartAsync() =>
            DbRetryAsync(async c =>
            {
                var seams = ChildStartBeforeCommit is null && ChildStartBeforeInsert is null && ChildStartAfterInsert is null
                    ? null
                    : new ChildStartSeams(ChildStartBeforeCommit, ChildStartBeforeInsert, ChildStartAfterInsert);
                var result = await WorkflowDao.StartChildWorkflowAsync(initStatus, parent, ownerXid, seams, c)
                    .ConfigureAwait(false);
                if (ChildStartAfterCommit is { } afterCommit)
                    await afterCommit(c).ConfigureAwait(false);
                return result;
            }, ct);
    }

    /// <summary>
    /// Decides whether the execution that claimed <paramref name="workflowId" /> with <paramref name="ownerXid" /> may
    /// start it, as Java's claimed <c>executeWorkflow</c>. The claim wrote the status, executor, deadline, attempt and
    /// owner, so this writes nothing unless the attempts are spent: then it dead-letters the workflow under the same
    /// token and throws <see cref="DbosMaxRecoveryAttemptsExceededException" />. A row that is no longer PENDING under
    /// the token (cancelled, finished, or claimed again since) gives a result that does not execute. Null when the row
    /// is gone.
    /// </summary>
    public async Task<WorkflowInitResult?> StartClaimedWorkflowAsync(
        string workflowId, string ownerXid, int maxRetries, CancellationToken ct = default)
    {
        var claim = await GetWorkflowClaimAsync(workflowId, ct).ConfigureAwait(false);
        if (claim is null)
            return null;
        if (claim.Status != WorkflowState.Pending || claim.OwnerXid != ownerXid)
            return new WorkflowInitResult(claim.Status, claim.DeadlineEpochMs, false, claim.Serialization);
        // In long: a MaxRecoveryAttempts of int.MaxValue would wrap maxRetries + 1.
        if ((long)claim.RecoveryAttempts > (long)maxRetries + 1)
        {
            if (await DbRetryAsync(c => WorkflowDao.DeadLetterOwnedWorkflowAsync(workflowId, ownerXid, c), ct).ConfigureAwait(false))
                throw new DbosMaxRecoveryAttemptsExceededException(workflowId, maxRetries);
            // Claimed again or cancelled between the read and the mark: the new state stands.
            return new WorkflowInitResult(claim.Status, claim.DeadlineEpochMs, false, claim.Serialization);
        }
        return new WorkflowInitResult(WorkflowState.Pending, claim.DeadlineEpochMs, true, claim.Serialization)
        {
            OwnerXid = ownerXid,
        };
    }

    /// <inheritdoc cref="Daos.WorkflowDao.GetWorkflowClaimAsync" />
    internal Task<WorkflowClaim?> GetWorkflowClaimAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetWorkflowClaimAsync(workflowId, c), ct);

    /// <inheritdoc cref="Daos.WorkflowDao.CancelOwnedWorkflowAsync" />
    public Task<bool> CancelOwnedWorkflowAsync(string workflowId, string ownerXid, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.CancelOwnedWorkflowAsync(workflowId, ownerXid, c), ct);

    public Task RecordWorkflowOutputAsync(string workflowId, string? result, CancellationToken ct = default) =>
        RecordWorkflowOutputAsync(workflowId, result, ownerXid: null, ct);

    /// <summary>Records the output while the row holds <paramref name="ownerXid" /> (when it is not null).</summary>
    public Task RecordWorkflowOutputAsync(string workflowId, string? result, string? ownerXid, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.RecordWorkflowOutputAsync(workflowId, result, ownerXid, c), ct);

    public Task RecordWorkflowErrorAsync(string workflowId, string? errorPayload, CancellationToken ct = default) =>
        RecordWorkflowErrorAsync(workflowId, errorPayload, ownerXid: null, ct);

    /// <summary>Records the error while the row holds <paramref name="ownerXid" /> (when it is not null).</summary>
    public Task RecordWorkflowErrorAsync(string workflowId, string? errorPayload, string? ownerXid, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.RecordWorkflowErrorAsync(workflowId, errorPayload, ownerXid, c), ct);

    public Task<WorkflowStatus?> GetWorkflowStatusAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetWorkflowStatusAsync(workflowId, c), ct);

    public Task<string?> GetWorkflowSerializationAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetWorkflowSerializationAsync(workflowId, c), ct);

    public Task<string?> GetWorkflowInputsAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetWorkflowInputsAsync(workflowId, c), ct);

    public Task<IReadOnlyList<WorkflowStatus>> ListWorkflowsAsync(ListWorkflowsInput input, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.ListWorkflowsAsync(input, c), ct);

    public Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput input, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetWorkflowAggregatesAsync(input, c), ct);

    public Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(IReadOnlyList<string> executorIds, string? appVersion, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.GetPendingWorkflowsAsync(executorIds, appVersion, c), ct);

    /// <summary>
    /// Polls the database until the workflow completes, then deserializes and returns the result.
    /// Port of Java's <c>WorkflowDAO.awaitWorkflowResult</c>. An output or error is read with the serialization recorded
    /// on the row (<paramref name="serializer" /> for a row recorded without one); a serialization
    /// <paramref name="serializer" /> does not know throws <see cref="DbosUnknownSerializationException" />, with
    /// nothing decoded. A dead-lettered workflow throws <see cref="DbosMaxRecoveryAttemptsExceededException" /> whose
    /// limit is unknown (<see cref="DbosMaxRecoveryAttemptsExceededException.IsMaxRetriesKnown" /> is false): the row does
    /// not store it.
    /// </summary>
    public async Task<T> AwaitWorkflowResultAsync<T>(string workflowId, IDbosSerializer serializer, CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var status = await GetWorkflowStatusAsync(workflowId, ct).ConfigureAwait(false);

            if (status is not null)
            {
                switch (status.Status)
                {
                    case WorkflowState.Success:
                        return (T)ArgumentCoercion.CoerceValue(ReaderOf(workflowId, status, serializer).Deserialize(status.Output as string), typeof(T))!;

                    case WorkflowState.Error:
                        var ex = ReaderOf(workflowId, status, serializer).DeserializeException(status.Error?.SerializedError);
                        throw ex ?? new InvalidOperationException($"Workflow {workflowId} failed with no error payload.");

                    case WorkflowState.Cancelled:
                        throw new DbosAwaitedWorkflowCancelledException(workflowId);

                    case WorkflowState.MaxRecoveryAttemptsExceeded:
                        // The row does not store the limit, and its attempt count does not give it back (a claim that a
                        // recovery took back before its start check counted one more), so the limit is unknown here.
                        throw new DbosMaxRecoveryAttemptsExceededException(workflowId);
                }
            }

            await Task.Delay(AwaitPollInterval, Clock, ct).ConfigureAwait(false);
        }
    }

    // The serializer that wrote the row's output or error, which is not the caller's for a portable row. Never the
    // caller's in place of one it does not know: its decoder would read another format.
    private static IDbosSerializer ReaderOf(string workflowId, WorkflowStatus status, IDbosSerializer serializer) =>
        DbosSerializers.Named(status.Serialization, serializer)
        ?? throw new DbosUnknownSerializationException(workflowId, status.Serialization!);

    public Task CancelWorkflowsAsync(IReadOnlyList<string> workflowIds, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.CancelWorkflowsAsync(workflowIds, c), ct);

    public Task ResumeWorkflowsAsync(IReadOnlyList<string> workflowIds, string? queueName, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.ResumeWorkflowsAsync(workflowIds, queueName, c), ct);

    public Task DeleteWorkflowsAsync(IReadOnlyList<string> workflowIds, bool deleteChildren, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.DeleteWorkflowsAsync(workflowIds, deleteChildren, c), ct);

    public Task<string> ForkWorkflowAsync(string originalWorkflowId, int startStep, ForkOptions options, CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.ForkWorkflowAsync(originalWorkflowId, startStep, options, c), ct);

    public Task TransitionDelayedWorkflowsAsync(CancellationToken ct = default) =>
        DbRetryAsync(c => WorkflowDao.TransitionDelayedWorkflowsAsync(c), ct);

    // ── Steps ─────────────────────────────────────────────────────────────

    public Task<IReadOnlyList<StepInfo>> ListWorkflowStepsAsync(
        string workflowId, bool loadOutput, int? limit, int? offset, CancellationToken ct = default) =>
        DbRetryAsync(c => StepsDao.ListWorkflowStepsAsync(workflowId, loadOutput, limit, offset, c), ct);

    public Task SleepAsync(string workflowId, int functionId, TimeSpan duration, CancellationToken ct = default) =>
        DbRetryAsync(c => StepsDao.SleepAsync(workflowId, functionId, duration, c), ct);

    /// <summary>
    /// Opens a connection and checks whether a step was already recorded, returning its prior result if so (one with
    /// neither output nor error for a step that returned null), or null if the step has not yet run.
    /// </summary>
    public async Task<StepResult?> CheckStepExecutionAsync(
        string workflowId, int functionId, string functionName, CancellationToken ct = default)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                return await StepsDao.CheckStepExecutionTxnAsync(connection, workflowId, functionId, functionName, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxRetries && IsRetryable(ex))
            {
                long delayMs = (long)(BaseRetryDelayMs * Math.Pow(2, attempt - 1));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Opens a connection and durably records a completed step result.</summary>
    public Task RecordStepResultAsync(StepResult result, long startTimeEpochMs, CancellationToken ct = default) =>
        RecordStepResultAsync(result, startTimeEpochMs, ownerXid: null, ct);

    /// <summary>
    /// Opens a connection and durably records a completed step result, while the workflow row holds
    /// <paramref name="ownerXid" /> (when it is not null).
    /// </summary>
    public async Task RecordStepResultAsync(StepResult result, long startTimeEpochMs, string? ownerXid, CancellationToken ct = default)
    {
        var endTimeEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = await OpenConnectionAsync(ct).ConfigureAwait(false);
                await StepsDao.RecordStepResultTxnAsync(connection, result, startTimeEpochMs, endTimeEpochMs, ownerXid, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxRetries && IsRetryable(ex))
            {
                long delayMs = (long)(BaseRetryDelayMs * Math.Pow(2, attempt - 1));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
    }

    // ── Queues ────────────────────────────────────────────────────────────

    public Task<bool> ClearQueueAssignmentAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => QueuesDao.ClearQueueAssignmentAsync(workflowId, c), ct);

    public Task<IReadOnlyList<string>> GetQueuePartitionsAsync(string queueName, CancellationToken ct = default) =>
        DbRetryAsync(c => QueuesDao.GetQueuePartitionsAsync(queueName, c), ct);

    /// <inheritdoc cref="Daos.QueuesDao.GetAndStartQueuedWorkflowsAsync" />
    public Task<IReadOnlyList<string>> GetAndStartQueuedWorkflowsAsync(
        Queue queue, string executorId, string? appVersion, string? partitionKey, string ownerXid,
        IReadOnlyCollection<WorkflowKey>? workflows = null, IReadOnlyCollection<string>? serializations = null,
        CancellationToken ct = default) =>
        DbRetryAsync(c => QueuesDao.GetAndStartQueuedWorkflowsAsync(queue, executorId, appVersion, partitionKey, ownerXid, workflows, serializations, c), ct);

    /// <inheritdoc cref="Daos.QueuesDao.ReenqueueForRecoveryAsync" />
    public Task<IReadOnlyList<string>> ReenqueueForRecoveryAsync(
        IReadOnlyList<string> executorIds, string? appVersion, string recoveryQueueName, CancellationToken ct = default) =>
        DbRetryAsync(c => QueuesDao.ReenqueueForRecoveryAsync(executorIds, appVersion, recoveryQueueName, c), ct);

    // ── Notifications / Events ────────────────────────────────────────────

    public Task SendAsync(
        string workflowId, int stepId, string destinationId, object? message,
        string? topic, string? messageId, string? serialization, CancellationToken ct = default) =>
        DbRetryAsync(c => NotificationsDao.SendAsync(workflowId, stepId, destinationId, message, topic, messageId, serialization, c), ct);

    public Task SendDirectAsync(
        string destinationId, object? message, string? topic, string? messageId, string? serialization, CancellationToken ct = default) =>
        DbRetryAsync(c => NotificationsDao.SendDirectAsync(destinationId, message, topic, messageId, serialization, c), ct);

    public Task<object?> RecvAsync(
        string workflowId, int stepId, int timeoutStepId, string? topic, TimeSpan? timeout, CancellationToken ct = default) =>
        DbRetryAsync(c => NotificationsDao.RecvAsync(workflowId, stepId, timeoutStepId, topic, timeout, c), ct);

    public Task SetEventAsync(
        string workflowId, int functionId, string key, object? message, bool asStep, string? serialization, CancellationToken ct = default) =>
        DbRetryAsync(c => NotificationsDao.SetEventAsync(workflowId, functionId, key, message, asStep, serialization, c), ct);

    public Task<object?> GetEventAsync(string targetId, string key, TimeSpan? timeout, CancellationToken ct = default) =>
        DbRetryAsync(c => NotificationsDao.GetEventAsync(targetId, key, timeout, c), ct);

    // ── Schedules ─────────────────────────────────────────────────────────

    public Task CreateScheduleAsync(WorkflowSchedule schedule, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.CreateScheduleAsync(schedule, c), ct);

    public Task<IReadOnlyList<WorkflowSchedule>> ListSchedulesAsync(
        IReadOnlyList<ScheduleStatus>? statuses = null,
        IReadOnlyList<string>? workflowNames = null,
        IReadOnlyList<string>? scheduleNamePrefixes = null,
        CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.ListSchedulesAsync(statuses, workflowNames, scheduleNamePrefixes, c), ct);

    public Task<WorkflowSchedule?> GetScheduleAsync(string name, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.GetScheduleAsync(name, c), ct);

    public Task PauseScheduleAsync(string name, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.PauseScheduleAsync(name, c), ct);

    public Task ResumeScheduleAsync(string name, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.ResumeScheduleAsync(name, c), ct);

    public Task UpdateScheduleLastFiredAtAsync(string name, DateTimeOffset lastFiredAt, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.UpdateScheduleLastFiredAtAsync(name, lastFiredAt, c), ct);

    public Task DeleteScheduleAsync(string name, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.DeleteScheduleAsync(name, c), ct);

    public Task ApplySchedulesAsync(IReadOnlyList<WorkflowSchedule> schedules, CancellationToken ct = default) =>
        DbRetryAsync(c => SchedulesDao.ApplySchedulesAsync(schedules, c), ct);

    // ── External state (event_dispatch_kv) ────────────────────────────────

    public Task<ExternalState?> GetExternalStateAsync(string service, string workflowName, string key, CancellationToken ct = default) =>
        DbRetryAsync(c => EventDispatchKvDao.GetExternalStateAsync(service, workflowName, key, c), ct);

    public Task<ExternalState> UpsertExternalStateAsync(ExternalState state, CancellationToken ct = default) =>
        DbRetryAsync(c => EventDispatchKvDao.UpsertExternalStateAsync(state, c), ct);

    // ── Streams ───────────────────────────────────────────────────────────

    public Task WriteStreamFromStepAsync(
        string workflowId, int functionId, string key, object? value, string? serializationFormat, CancellationToken ct = default) =>
        DbRetryAsync(c => StreamsDao.WriteStreamFromStepAsync(workflowId, functionId, key, value, serializationFormat, c), ct);

    public Task WriteStreamFromWorkflowAsync(
        string workflowId, int functionId, string key, object? value, string? serializationFormat, CancellationToken ct = default) =>
        DbRetryAsync(c => StreamsDao.WriteStreamFromWorkflowAsync(workflowId, functionId, key, value, serializationFormat, c), ct);

    public Task CloseStreamAsync(string workflowId, int functionId, string key, CancellationToken ct = default) =>
        DbRetryAsync(c => StreamsDao.CloseStreamAsync(workflowId, functionId, key, c), ct);

    public Task<object?> ReadStreamAsync(string workflowId, string key, int offset, CancellationToken ct = default) =>
        DbRetryAsync(c => StreamsDao.ReadStreamAsync(workflowId, key, offset, c), ct);

    public Task<IReadOnlyDictionary<string, IReadOnlyList<object?>>> GetAllStreamEntriesAsync(string workflowId, CancellationToken ct = default) =>
        DbRetryAsync(c => StreamsDao.GetAllStreamEntriesAsync(workflowId, c), ct);

    // ── Retry infrastructure ──────────────────────────────────────────────

    /// <summary>
    /// Determines whether a database exception is a transient connection or serialization failure
    /// that warrants a retry. Subclasses may override to add dialect-specific codes.
    /// </summary>
    protected virtual bool IsRetryable(Exception exception) => false;

    // A dialect's transient faults, and a child start's race between two statements (WorkflowDao.StartChildWorkflowAsync).
    private bool IsTransient(Exception exception) =>
        exception is DbosWorkflowExecutionConflictException { IsTransient: true } || IsRetryable(exception);

    private async Task<T> DbRetryAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await operation(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < MaxRetries && IsTransient(ex))
            {
                long delayMs = (long)(BaseRetryDelayMs * Math.Pow(2, attempt - 1));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task DbRetryAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await operation(ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxRetries && IsTransient(ex))
            {
                long delayMs = (long)(BaseRetryDelayMs * Math.Pow(2, attempt - 1));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), ct).ConfigureAwait(false);
            }
        }
    }
}
