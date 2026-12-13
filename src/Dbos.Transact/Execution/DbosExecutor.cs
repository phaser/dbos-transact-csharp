using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Dbos.Transact.Context;
using Dbos.Transact.Database;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Internal;
using Dbos.Transact.Json;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using WorkflowTimeout = Dbos.Transact.Workflow.Timeout;

namespace Dbos.Transact.Execution;

/// <summary>
/// Core durable-workflow engine. Initialises workflow state in the system database,
/// executes the workflow body on a background task, checkpoints each step, and supports
/// idempotent replay on crash-recovery.
/// Port of Java's <c>DBOSExecutor</c>.
/// </summary>
public sealed class DbosExecutor : IAsyncDisposable
{
    private readonly SystemDatabase _db;
    private readonly IDbosSerializer _serializer;
    private readonly string _executorId;
    private readonly string? _appVersion;
    private readonly string? _appId;
    private readonly QueueRegistry _queueRegistry;
    // Keyed by workflow and owner token, as Java's ActiveExecution: a workflow recovered while a stale execution of it
    // still runs here starts again under a new token, and the stale one stops at its next checkpoint. Keyed by the
    // workflow alone, the new execution would be turned away and the workflow left PENDING with no runner.
    private readonly ConcurrentDictionary<(string WorkflowId, string? OwnerXid), bool> _workflowsInProgress = new();
    private readonly ConcurrentDictionary<string, RegisteredWorkflow> _workflowMap = new();

    public DbosExecutor(
        SystemDatabase db,
        IDbosSerializer serializer,
        string? executorId = null,
        string? appVersion = null,
        string? appId = null,
        QueueRegistry? queueRegistry = null)
    {
        _db = db;
        _serializer = serializer;
        _executorId = executorId ?? Guid.NewGuid().ToString();
        _appVersion = appVersion;
        _appId = appId;
        _queueRegistry = queueRegistry ?? new QueueRegistry();
    }

    public string ExecutorId => _executorId;

    /// <summary>App version reported on workflows started by this executor.</summary>
    public string? LatestApplicationVersion => _appVersion;

    /// <summary>
    /// Looks up a workflow by its fully qualified name (workflowName, className, instanceName). The registry is keyed by
    /// the joined <c>name/class/instance</c> string, where <c>"A/B"</c> + <c>"C"</c> and <c>"A"</c> + <c>"B/C"</c> meet:
    /// the workflow found must match each component too, else there is none.
    /// </summary>
    public RegisteredWorkflow? GetRegisteredWorkflow(string workflowName, string? className, string? instanceName = null)
    {
        var fq = RegisteredWorkflow.FullyQualifiedName(workflowName, className ?? string.Empty, instanceName);
        return _workflowMap.TryGetValue(fq, out var wf) && KeyOf(wf) == WorkflowKey.Of(workflowName, className, instanceName)
            ? wf
            : null;
    }

    private static WorkflowKey KeyOf(RegisteredWorkflow workflow) =>
        WorkflowKey.Of(workflow.WorkflowName, workflow.ClassName, workflow.InstanceName);

    /// <summary>Returns all registered workflows.</summary>
    public IReadOnlyCollection<RegisteredWorkflow> GetRegisteredWorkflows() => _workflowMap.Values.ToArray();

    /// <summary>Looks up a queue registered on this executor.</summary>
    public Queue? GetQueue(string queueName) => _queueRegistry.Get(queueName);

    /// <summary>Returns a snapshot of all queues registered on this executor (including the internal queue).</summary>
    public IReadOnlyList<Queue> GetQueues() => _queueRegistry.GetSnapshot();

    /// <summary>
    /// True when this executor has been deactivated (see <see cref="DeactivateLifecycleListeners"/>).
    /// </summary>
    public bool IsDeactivated => _isDeactivated;

    private volatile bool _isDeactivated;

    /// <summary>
    /// Marks this executor as deactivated. Mirrors Java's <c>DBOSExecutor.deactivateLifecycleListeners</c>;
    /// for the C# port v1 it is a no-op flag toggle exposed through the admin <c>/deactivate</c> endpoint.
    /// </summary>
    public void DeactivateLifecycleListeners() => _isDeactivated = true;

    /// <summary>
    /// Returns the PENDING workflows of <paramref name="executorIds"/>, of every application version, to their queues
    /// (the internal queue for a workflow that had none) and returns their IDs. This executor runs none of them
    /// itself: whichever executor next polls such a queue claims the workflow, and that claim admits exactly one
    /// runner, so a repeated recovery request costs nothing. Used by the admin server and the Conductor. Port of
    /// Java's <c>recoverPendingWorkflows</c> with no version, as Java's admin server calls it.
    /// </summary>
    public Task<IReadOnlyList<string>> RecoverPendingWorkflowsAsync(
        IReadOnlyList<string> executorIds, CancellationToken ct = default) =>
        RecoverPendingWorkflowsAsync(executorIds, appVersion: null, ct);

    /// <summary>
    /// As <see cref="RecoverPendingWorkflowsAsync(IReadOnlyList{string}, CancellationToken)"/>, limited to the rows of
    /// <paramref name="appVersion"/> when it is not null: the scope of the recovery at launch.
    /// </summary>
    internal Task<IReadOnlyList<string>> RecoverPendingWorkflowsAsync(
        IReadOnlyList<string> executorIds, string? appVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(executorIds);
        return _db.ReenqueueForRecoveryAsync(executorIds, appVersion, Constants.DbosInternalQueue, ct);
    }

    /// <summary>The keys (name, class, instance) of the workflows registered here: the queue service claims only these.</summary>
    internal IReadOnlyCollection<WorkflowKey> RegisteredWorkflowKeys => _workflowMap.Values.Select(KeyOf).ToArray();

    /// <summary>
    /// The serializations this executor reads (see <see cref="DbosSerializers.Named" />): the queue service claims only
    /// rows recorded with one of these, or with none.
    /// </summary>
    internal IReadOnlyCollection<string> KnownSerializations => DbosSerializers.KnownNames(_serializer);

    /// <summary>Reads the durable external-state value for the given (service, workflow, key).</summary>
    public Task<ExternalState?> GetExternalStateAsync(string service, string workflowName, string key, CancellationToken ct = default) =>
        _db.GetExternalStateAsync(service, workflowName, key, ct);

    /// <summary>Upserts a durable external-state value, returning the post-upsert state.</summary>
    public Task<ExternalState> UpsertExternalStateAsync(ExternalState state, CancellationToken ct = default) =>
        _db.UpsertExternalStateAsync(state, ct);

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>Registers a workflow so it can be found by <see cref="ExecuteWorkflowByIdAsync"/>.</summary>
    public void RegisterWorkflow(RegisteredWorkflow workflow) =>
        _workflowMap.TryAdd(workflow.FqName, workflow);

    /// <summary>
    /// Durably starts a workflow: writes the DB record, then executes the workflow body
    /// on a background task. Returns a handle that resolves to the workflow result.
    /// Port of Java's <c>executeWorkflow</c>.
    /// <para>
    /// Called from a workflow body that this executor runs (not from inside a step), it starts a <b>child</b> of that
    /// workflow: the start takes the parent's next function ID N before anything else (so starts made one after the
    /// other take their IDs in call order, also when they run concurrently), the child's ID is
    /// <see cref="StartWorkflowOptions.WorkflowId" /> or else <c>"&lt;parentId&gt;-&lt;N&gt;"</c>, and the child's row and
    /// the parent's record of the start are written in one transaction, only while the parent's execution owns the
    /// parent. A replay of the parent returns the recorded child, or throws the recorded refusal, and starts nothing
    /// (see <see cref="SystemDatabase.StartChildWorkflowAsync" />). A start through another executor than the one that
    /// runs the body is not a child start: it starts an unrelated workflow, as before.
    /// </para>
    /// <para>
    /// A start from inside a step is refused with <see cref="InvalidOperationException" />, as Java refuses it: a step
    /// body can run more than once (its retries, a crash before its checkpoint), and each run would start one more
    /// workflow. Nothing is started, nothing recorded, and no function ID of the workflow is taken; the step fails as
    /// with any exception of its body. Move the start into the workflow body.
    /// </para>
    /// </summary>
    /// <param name="isDequeuedRequest">
    /// Counts the start as a dequeue: it may take an existing PENDING workflow that holds no owner token (a resumed or
    /// a legacy row), and counts an attempt when it does. It never takes over a claimed or running execution: on a
    /// PENDING workflow that holds a token it runs no body, counts no attempt, and returns a handle that waits for that
    /// execution's result, as a plain start of a workflow already in progress does. A start that would not run what it
    /// takes takes nothing: with a <see cref="StartWorkflowOptions.QueueName" /> the flag is ignored (the queue runs the
    /// workflow), and an existing workflow in a serialization this executor does not know throws
    /// <see cref="DbosUnknownSerializationException" /> before anything is written. The queue service does not use it:
    /// its claim gives the token itself.
    /// </param>
    public Task<WorkflowHandle<T>> StartWorkflowAsync<T>(
        RegisteredWorkflow workflow,
        object?[]? args = null,
        StartWorkflowOptions? options = null,
        WorkflowInfo? parent = null,
        bool isDequeuedRequest = false,
        CancellationToken ct = default)
    {
        if (DbosContextHolder.Get() is { IsInWorkflow: true, IsInStep: true } stepContext)
            return Task.FromException<WorkflowHandle<T>>(new InvalidOperationException(
                $"Cannot start workflow '{workflow.WorkflowName}' from inside step {stepContext.StepId} of workflow " +
                $"{stepContext.WorkflowId}: a step can run more than once, and each run would start another workflow. " +
                "Move the start into the workflow body."));

        // A child start reserves its function ID here, synchronously: before this call's first await.
        if (parent is null && !isDequeuedRequest
            && DbosContextHolder.Get() is { IsInWorkflow: true, IsInStep: false } context
            && ReferenceEquals(context.Executor, this))
        {
            if (RefusedAsAChild(workflow, context) is { } refusal)
                return Task.FromException<WorkflowHandle<T>>(refusal);
            var functionId = context.GetAndIncrementFunctionId();
            return StartChildWorkflowAsync<T>(workflow, args, options, context, functionId, ct);
        }

        return StartWorkflowCoreAsync<T>(workflow, args, options, parent, isDequeuedRequest, isRecoveryRequest: false, ct);
    }

    // A child start of a workflow named exactly like a recorded wait is refused before any function ID is taken (the
    // owner's choice): the name is reserved for the record of a wait, whose kind is its name with an awaited ID. A
    // replay meets the same refusal at the same point. Outside a child start such a workflow runs as any other.
    private static InvalidOperationException? RefusedAsAChild(RegisteredWorkflow workflow, DbosContext context) =>
        string.Equals(workflow.WorkflowName, RecordedWait.FunctionName, StringComparison.Ordinal)
            ? new InvalidOperationException(
                $"Workflow '{workflow.WorkflowName}' cannot be started as a child of workflow {context.WorkflowId}: the " +
                "name is reserved for the record of a wait. Start it outside a workflow body, or rename it.")
            : null;

    // A start in a body: see StartWorkflowAsync. The owner token is made here, before the first write, and every retry
    // of the start reuses it, so a retry after a lost acknowledgement knows the committed child as its own and runs it
    // (once); a replay in a later execution has another token and only attaches.
    private async Task<WorkflowHandle<T>> StartChildWorkflowAsync<T>(
        RegisteredWorkflow workflow,
        object?[]? args,
        StartWorkflowOptions? options,
        DbosContext context,
        int functionId,
        CancellationToken ct)
    {
        var parentId = context.WorkflowId!;
        var opts = options ?? new StartWorkflowOptions();
        var childId = opts.WorkflowId ?? $"{parentId}-{functionId}";
        var (timeout, deadline) = ResolveChildTimeout(opts, context.DeadlineEpochMs);
        var ownerXid = Guid.NewGuid().ToString();

        var initStatus = new WorkflowStatusInternal(
            WorkflowId: childId,
            WorkflowName: workflow.WorkflowName,
            ClassName: workflow.ClassName,
            InstanceName: workflow.InstanceName,
            QueueName: opts.QueueName,
            DeduplicationId: opts.DeduplicationId,
            Priority: opts.Priority,
            QueuePartitionKey: opts.QueuePartitionKey,
            Delay: opts.Delay,
            AuthenticatedUser: null,
            AssumedRole: null,
            AuthenticatedRoles: null,
            Inputs: _serializer.Serialize(args),
            ExecutorId: _executorId,
            AppVersion: opts.AppVersion ?? _appVersion,
            AppId: _appId,
            Timeout: timeout,
            Deadline: deadline,
            ParentWorkflowId: parentId,
            Serialization: _serializer.Name);
        var parent = new ChildStartParent(
            parentId, functionId, context.OwnerXid ?? string.Empty, context.RowSerializer ?? _serializer);

        var result = await _db.StartChildWorkflowAsync(initStatus, parent, ownerXid, ct).ConfigureAwait(false);

        if (result.Refusal is not null)
            throw result.Refusal;
        if (result.RecordedRefusal is not null)
            throw ChildStartRefusals.Replay(
                result.RecordedRefusal, result.RecordedRefusalOutput, result.RecordedRefusalSerialization, _serializer,
                result.ChildWorkflowId);

        if (!result.ShouldExecuteOnThisExecutor)
            return new WorkflowHandleDbPoll<T>(_db, _serializer, result.ChildWorkflowId) { Issuer = this, FromChildStart = true };

        // The body's context is the one a queued or recovered child gets from its claim: no public Parent, Timeout or
        // Deadline; the stored deadline (DeadlineEpochMs) is its children's, as on every path.
        var admitted = new WorkflowInitResult(WorkflowState.Pending, result.DeadlineEpochMs, true, result.Serialization)
        {
            OwnerXid = result.OwnerXid,
        };
        return await RunAdmittedWorkflowAsync<T>(
            workflow, args, result.ChildWorkflowId, parent: null, timeout: null, deadline: null, admitted, fromChildStart: true)
            .ConfigureAwait(false);
    }

    // A child's timeout and deadline, as Java's DBOSContext.resolveTimeoutAndDeadline: a deadline given for the call wins;
    // else an explicit timeout (the start stores a direct child's deadline as its insert time plus the timeout, as Java's
    // insertWorkflowStatus; a queued child's claim sets it); else Timeout.None gives neither; else (no timeout, or
    // Timeout.Inherit) the parent's stored deadline, never its timeout: the timeout is the parent's own budget, already
    // spent down to that deadline.
    private static (TimeSpan? Timeout, DateTimeOffset? Deadline) ResolveChildTimeout(
        StartWorkflowOptions opts, long? parentDeadlineEpochMs) =>
        opts switch
        {
            { Deadline: { } deadline } => (null, deadline),
            { Timeout: WorkflowTimeout.Explicit explicitTimeout } => (explicitTimeout.Value, null),
            { Timeout: WorkflowTimeout.None } => (null, null),
            _ => (null, parentDeadlineEpochMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null),
        };

    // The public signature above stays as it was; the recovery flag reaches the database only through here.
    private async Task<WorkflowHandle<T>> StartWorkflowCoreAsync<T>(
        RegisteredWorkflow workflow,
        object?[]? args,
        StartWorkflowOptions? options,
        WorkflowInfo? parent,
        bool isDequeuedRequest,
        bool isRecoveryRequest,
        CancellationToken ct)
    {
        var opts = options ?? new StartWorkflowOptions();
        var workflowId = opts.WorkflowId ?? Guid.NewGuid().ToString();

        var inputs = _serializer.Serialize(args);

        TimeSpan? timeout = opts.Timeout switch
        {
            WorkflowTimeout.Explicit exp => exp.Value,
            WorkflowTimeout.None => null,
            _ => null,
        };

        var initStatus = new WorkflowStatusInternal(
            WorkflowId: workflowId,
            WorkflowName: workflow.WorkflowName,
            ClassName: workflow.ClassName,
            InstanceName: workflow.InstanceName,
            QueueName: opts.QueueName,
            DeduplicationId: opts.DeduplicationId,
            Priority: opts.Priority,
            QueuePartitionKey: opts.QueuePartitionKey,
            Delay: opts.Delay,
            AuthenticatedUser: null,
            AssumedRole: null,
            AuthenticatedRoles: null,
            Inputs: inputs,
            ExecutorId: _executorId,
            AppVersion: opts.AppVersion ?? _appVersion,
            AppId: _appId,
            Timeout: timeout,
            Deadline: opts.Deadline,
            ParentWorkflowId: parent?.WorkflowId,
            Serialization: _serializer.Name);

        // Mirror Java DBOSExecutor: missing/non-positive MaxRecoveryAttempts falls back to the default.
        var maxRetries = workflow.MaxRecoveryAttempts > 0
            ? workflow.MaxRecoveryAttempts
            : Constants.DefaultMaxRecoveryAttempts;

        // A recovery or dequeue start may take an existing row (one that holds no owner token). It decides here, before
        // any write, that it will run what it takes, so a refusal writes nothing (no token, no attempt, no executor
        // move) and leaves the row to a start that can run it. The flags matter only for an existing row this call
        // runs: a start given a queue never runs the body here (the queue does), and a row that does not exist yet is
        // inserted under this call's token flagged or not, so both go on as plain starts (a row someone writes in
        // between is then never taken). An existing row in a serialization this executor cannot read is refused; a
        // row's serialization never changes once written.
        if (isDequeuedRequest || isRecoveryRequest)
        {
            var existing = opts.QueueName is null
                ? await _db.GetWorkflowClaimAsync(workflowId, ct).ConfigureAwait(false)
                : null;
            if (existing is null)
                (isDequeuedRequest, isRecoveryRequest) = (false, false);
            else if (DbosSerializers.Named(existing.Serialization, _serializer) is null)
                throw new DbosUnknownSerializationException(workflowId, existing.Serialization!);
        }

        var initResult = await _db.InitWorkflowStatusAsync(
            initStatus, maxRetries, isRecoveryRequest: isRecoveryRequest, isDequeuedRequest: isDequeuedRequest, ct)
            .ConfigureAwait(false);

        // Queued workflows wait for the QueueService to dequeue them; don't run the body here.
        if (opts.QueueName is not null)
            return new WorkflowHandleDbPoll<T>(_db, _serializer, workflowId) { Issuer = this };

        // Only a PENDING workflow runs. One that was cancelled, failed or finished between its claim and here is left
        // as it is, not run and not overwritten.
        if (!initResult.ShouldExecuteOnThisExecutor || initResult.Status != WorkflowState.Pending)
            return new WorkflowHandleDbPoll<T>(_db, _serializer, workflowId) { Issuer = this };

        return await RunAdmittedWorkflowAsync<T>(workflow, args, workflowId, parent, timeout, opts.Deadline, initResult)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Starts a workflow that this executor's queue service claimed with <paramref name="claimToken" />, as Java's
    /// <c>executeWorkflowById(workflowId, ownerXid)</c>. It runs only while its row is PENDING under that token: a
    /// claim that another executor took over since (after a recovery), or that was cancelled, starts nothing. The
    /// claim counted the attempt; a workflow past its attempts is dead-lettered under the token. Inputs that cannot
    /// be read are a data error: the workflow fails with its cause, under the token, and the others go on. Returns the
    /// handle of the execution it started, or null when it started none.
    /// </summary>
    /// <exception cref="DbosWorkflowOwnershipLostException">The claim no longer holds when its data error is recorded.</exception>
    /// <exception cref="DbosMaxRecoveryAttemptsExceededException">The workflow was dead-lettered.</exception>
    internal async Task<WorkflowHandle<object?>?> ExecuteClaimedWorkflowAsync(string workflowId, string claimToken, CancellationToken ct)
    {
        var status = await _db.GetWorkflowStatusAsync(workflowId, ct).ConfigureAwait(false);
        if (status is null)
            return null;

        // The claim takes only workflows registered here (each of name, class and instance matched), and a registration
        // is never removed, so only a provider that ignores the claim's filter gets here. Never an ERROR: an executor
        // that has the workflow can run it. The row stays PENDING under this executor, as Java leaves it, and the next
        // recovery of this executor re-enqueues it.
        var workflow = GetRegisteredWorkflow(status.WorkflowName ?? string.Empty, status.ClassName, status.InstanceName)
            ?? throw new DbosWorkflowFunctionNotFoundException(workflowId, RegisteredWorkflow.FullyQualifiedName(
                status.WorkflowName ?? string.Empty, status.ClassName ?? string.Empty, status.InstanceName));

        // The same for a serialization this executor does not know: a gap of this executor, not of the data. Nothing is
        // decoded or written, least of all in a format other than the row's.
        var rowSerializer = DbosSerializers.Named(status.Serialization, _serializer)
            ?? throw new DbosUnknownSerializationException(workflowId, status.Serialization!);

        object?[]? inputs;
        try
        {
            var rawInputs = await _db.GetWorkflowInputsAsync(workflowId, ct).ConfigureAwait(false);
            inputs = DecodeInputs(workflowId, workflow, rawInputs, status.Serialization);
        }
        catch (DbosWorkflowInputsException ex)
        {
            // Recorded with the row's serializer, as Java's persistWorkflowError. Only while the claim holds: a
            // cancellation or a new claim since then stands.
            await _db.RecordWorkflowErrorAsync(workflowId, rowSerializer.SerializeException(ex), claimToken, ct).ConfigureAwait(false);
            return null;
        }

        var maxRetries = workflow.MaxRecoveryAttempts > 0
            ? workflow.MaxRecoveryAttempts
            : Constants.DefaultMaxRecoveryAttempts;
        var initResult = await _db.StartClaimedWorkflowAsync(workflowId, claimToken, maxRetries, ct).ConfigureAwait(false);
        if (initResult is null || !initResult.ShouldExecuteOnThisExecutor)
            return null;

        return await RunAdmittedWorkflowAsync<object?>(
            workflow, inputs, workflowId, parent: null, timeout: null, deadline: null, initResult).ConfigureAwait(false);
    }

    // Runs the body of a workflow whose start the database admitted under initResult.OwnerXid. Its steps, output and
    // error are written with the row's serializer, the one its inputs and earlier checkpoints were written with.
    private async Task<WorkflowHandle<T>> RunAdmittedWorkflowAsync<T>(
        RegisteredWorkflow workflow,
        object?[]? args,
        string workflowId,
        WorkflowInfo? parent,
        TimeSpan? timeout,
        DateTimeOffset? deadline,
        WorkflowInitResult initResult,
        bool fromChildStart = false)
    {
        // Never this executor's own in place of a serialization it does not know: nothing is written in a format other
        // than the row's. (A claimed start checks it before it starts, and a flagged public start before its init, so
        // neither takes a row it cannot run; this is the last guard.)
        var rowSerializer = DbosSerializers.Named(initResult.Serialization, _serializer)
            ?? throw new DbosUnknownSerializationException(workflowId, initResult.Serialization!);

        // Already past deadline — cancel immediately, only while this start still owns the workflow.
        if (initResult.DeadlineEpochMs.HasValue
            && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > initResult.DeadlineEpochMs.Value)
        {
            if (initResult.OwnerXid is not null)
                await _db.CancelOwnedWorkflowAsync(workflowId, initResult.OwnerXid, CancellationToken.None).ConfigureAwait(false);
            else
                await _db.CancelWorkflowsAsync([workflowId], CancellationToken.None).ConfigureAwait(false);
            return new WorkflowHandleDbPoll<T>(_db, _serializer, workflowId) { Issuer = this, FromChildStart = fromChildStart };
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        _ = Task.Run(async () =>
        {
            if (!_workflowsInProgress.TryAdd((workflowId, initResult.OwnerXid), true))
                return;

            try
            {
                DbosContextHolder.Set(new DbosContext(
                    workflowId, parent, timeout, deadline, workflow.SerializationStrategy)
                {
                    OwnerXid = initResult.OwnerXid,
                    RowSerializer = rowSerializer,
                    DeadlineEpochMs = initResult.DeadlineEpochMs,
                    Executor = this,
                });

                T output = await InvokeWorkflowAsync<T>(workflow, args).ConfigureAwait(false);

                var serializedOutput = rowSerializer.Serialize(output);
                await _db.RecordWorkflowOutputAsync(workflowId, serializedOutput, initResult.OwnerXid).ConfigureAwait(false);

                tcs.SetResult(output);
            }
            catch (Exception ex)
            {
                // A child start's race between two database statements that outlasted the database retries is transient:
                // the workflow is not ended by it, and stays PENDING under this execution for its recovery, whose replay
                // tries the start again (nothing was recorded at its function ID).
                if (ex is not DbosWorkflowExecutionConflictException { IsTransient: true })
                {
                    try
                    {
                        var serializedError = rowSerializer.SerializeException(ex);
                        await _db.RecordWorkflowErrorAsync(workflowId, serializedError, initResult.OwnerXid).ConfigureAwait(false);
                    }
                    catch
                    {
                        // best-effort: DB write failed (or this execution no longer owns the workflow), but we still
                        // surface the original exception
                    }
                }

                tcs.SetException(ex);
            }
            finally
            {
                DbosContextHolder.Clear();
                _workflowsInProgress.TryRemove((workflowId, initResult.OwnerXid), out _);
            }
        }, CancellationToken.None);

        return new WorkflowHandleTcs<T>(workflowId, tcs, _db)
        {
            Issuer = this,
            AdmissionToken = initResult.OwnerXid,
            FromChildStart = fromChildStart,
        };
    }

    /// <summary>
    /// A recorded wait (issue #109) when the ambient context is a body that this executor runs, not a step: it takes the
    /// body's next function ID now, synchronously, and gives the awaited workflow's durable end (see
    /// <see cref="SystemDatabase.AwaitRecordedEndAsync" />). Null elsewhere: the caller waits as before.
    /// </summary>
    internal Task<T>? TryAwaitRecorded<T>(
        string workflowId, Task? live, string? admissionToken, bool missingIsAnEnd, CancellationToken ct)
    {
        if (DbosContextHolder.Get() is not { IsInWorkflow: true, IsInStep: false } context
            || !ReferenceEquals(context.Executor, this))
            return null;
        // A body's own end comes only after this wait: refused before anything is taken or recorded (the owner's
        // choice), where it would otherwise wait until the body's deadline, or for ever without one. A replay meets the
        // same refusal at the same point, so the IDs around it stay the same.
        if (string.Equals(workflowId, context.WorkflowId, StringComparison.Ordinal))
            return Task.FromException<T>(new InvalidOperationException(
                $"Workflow {workflowId} cannot wait for its own result: its end comes only after this wait."));
        var functionId = context.GetAndIncrementFunctionId();
        return AwaitRecordedAsync<T>(context, functionId, workflowId, live, admissionToken, missingIsAnEnd, ct);
    }

    private async Task<T> AwaitRecordedAsync<T>(
        DbosContext context, int functionId, string workflowId, Task? live, string? admissionToken, bool missingIsAnEnd,
        CancellationToken ct)
    {
        var end = await AwaitRecordedEndAsync(context, functionId, workflowId, live, admissionToken, missingIsAnEnd, ct)
            .ConfigureAwait(false);
        return end.Give<T>(_serializer);
    }

    private Task<WaitEnd> AwaitRecordedEndAsync(
        DbosContext context, int functionId, string workflowId, Task? live, string? admissionToken, bool missingIsAnEnd,
        CancellationToken ct) =>
        _db.AwaitRecordedEndAsync(new RecordedWaitCall(
            context.WorkflowId!, functionId, context.OwnerXid ?? string.Empty, context.DeadlineEpochMs, workflowId, _serializer, live,
            admissionToken, missingIsAnEnd), ct);

    /// <summary>
    /// Loads a previously-enqueued or crashed workflow from the database by ID and re-executes it.
    /// The caller is responsible for ensuring the workflow is already in a runnable state (PENDING or ENQUEUED).
    /// Port of Java's <c>executeWorkflowById</c>. With <paramref name="isRecoveryRequest" /> or
    /// <paramref name="isDequeuedRequest" />, it runs a PENDING workflow only when it holds no owner token (a resumed or a
    /// legacy row), and counts an attempt when it does. Neither flag takes over a claimed or running execution: a
    /// PENDING workflow that holds a token runs no body here and counts no attempt. A crashed execution's workflow is
    /// recovered by returning it to its queue (<see cref="RecoverPendingWorkflowsAsync(IReadOnlyList{string}, CancellationToken)" />),
    /// whose claim then gives it a new token.
    /// </summary>
    public async Task ExecuteWorkflowByIdAsync(
        string workflowId,
        bool isRecoveryRequest,
        bool isDequeuedRequest,
        CancellationToken ct = default)
    {
        var status = await _db.GetWorkflowStatusAsync(workflowId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Workflow not found: {workflowId}");

        var workflow = GetRegisteredWorkflow(status.WorkflowName ?? string.Empty, status.ClassName, status.InstanceName)
            ?? throw new DbosWorkflowFunctionNotFoundException(workflowId, RegisteredWorkflow.FullyQualifiedName(
                status.WorkflowName ?? string.Empty, status.ClassName ?? string.Empty, status.InstanceName));

        var rawInputs = await _db.GetWorkflowInputsAsync(workflowId, ct).ConfigureAwait(false);
        var serialization = await _db.GetWorkflowSerializationAsync(workflowId, ct).ConfigureAwait(false);
        var inputs = DecodeInputs(workflowId, workflow, rawInputs, serialization);

        var opts = new StartWorkflowOptions { WorkflowId = workflowId };

        await StartWorkflowCoreAsync<object?>(
            workflow, inputs, opts, parent: null,
            isDequeuedRequest: isDequeuedRequest, isRecoveryRequest: isRecoveryRequest, ct: ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Turns a workflow's recorded inputs into arguments for its registered function: decoded with the serialization
    /// recorded on the row (not necessarily this executor's), then converted to the declared parameter types. The
    /// portable serializer, for one, decodes an argument array to a <see cref="JsonElement"/>. Portable inputs come as
    /// an array (written by this port) or as the <c>positionalArgs</c> envelope of the other runtimes (as Java's
    /// <c>SerializationUtil.deserializePositionalArgs</c>); named arguments are refused.
    /// </summary>
    private object?[]? DecodeInputs(string workflowId, RegisteredWorkflow workflow, string? rawInputs, string? serialization)
    {
        if (rawInputs is null)
            return null;

        var serializer = DbosSerializers.Named(serialization, _serializer)
            ?? throw new DbosUnknownSerializationException(workflowId, serialization!);
        object? decoded;
        try
        {
            decoded = serializer.Deserialize(rawInputs);
        }
        catch (Exception ex)
        {
            // Whatever a serializer throws on these bytes (a csharp_stj value with no type name fails in
            // Type.GetType(null), for one) is a fault of the recorded data, not of this executor.
            throw new DbosWorkflowInputsException(workflowId, serialization, "they do not decode", ex);
        }

        object?[] args = decoded switch
        {
            object?[] array => array,
            JsonElement { ValueKind: JsonValueKind.Array } element => Elements(element),
            JsonElement { ValueKind: JsonValueKind.Object } envelope when serializer is DbosPortableSerializer =>
                PositionalArgs(workflowId, serialization, envelope),
            _ => throw new DbosWorkflowInputsException(
                workflowId, serialization, $"they decode to {decoded?.GetType().Name ?? "null"}, not an argument array"),
        };
        // A null where the method takes a CancellationToken is CancellationToken.None: what a proxy call stores for the
        // token, which never reaches its child (WithoutCancellationTokens).
        var parameters = workflow.WorkflowMethod.GetParameters();
        for (var i = 0; i < parameters.Length && i < args.Length; i++)
        {
            if (args[i] is null && parameters[i].ParameterType == typeof(CancellationToken))
                args[i] = CancellationToken.None;
        }
        try
        {
            return ArgumentCoercion.Coerce(args, workflow.WorkflowMethod);
        }
        catch (ArgumentException ex)
        {
            throw new DbosWorkflowInputsException(workflowId, serialization, "they do not match the declared parameters", ex);
        }
    }

    private static object?[] Elements(JsonElement array) =>
        array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.Null ? null : (object?)e).ToArray();

    private static object?[] PositionalArgs(string workflowId, string? serialization, JsonElement envelope)
    {
        foreach (var property in envelope.EnumerateObject())
        {
            if (property.NameEquals("namedArgs") && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.EnumerateObject().Any())
                throw new DbosWorkflowInputsException(workflowId, serialization, "they hold named arguments, which a .NET workflow cannot take");
        }

        if (!envelope.TryGetProperty("positionalArgs", out var positional) || positional.ValueKind == JsonValueKind.Null)
            return [];
        if (positional.ValueKind != JsonValueKind.Array)
            throw new DbosWorkflowInputsException(workflowId, serialization, "their positionalArgs is not an array");
        return Elements(positional);
    }

    /// <summary>
    /// Creates an invocation handler suitable for use with <see cref="DbosProxyFactory"/>.
    /// The returned handler intercepts <c>[Step]</c> calls and checkpoints them durably.
    /// </summary>
    public DbosInvocationInterceptor.InvocationHandler CreateInvocationHandler() =>
        HandleInvocationAsync;

    // ── Invocation handler ────────────────────────────────────────────────────

    private async Task<object?> HandleInvocationAsync(
        object target, string? instanceName, MethodInfo method, object?[] args, CancellationToken ct)
    {
        var isStep = method.IsDefined(typeof(StepAttribute), inherit: true);

        if (isStep)
            return await ExecuteStepAsync(target, method, args, ct).ConfigureAwait(false);

        // Another instance's proxy, or no workflow at all: unchanged, also in a step of this instance's body.
        var context = DbosContextHolder.Get();
        if (context is not { IsInWorkflow: true } || !ReferenceEquals(context.Executor, this))
            throw new NotSupportedException(
                $"Calling [{nameof(WorkflowAttribute)}] methods directly through the proxy is not yet supported. " +
                $"Use {nameof(StartWorkflowAsync)} to start a workflow.");
        if (context.IsInStep)
            throw new InvalidOperationException(
                $"Cannot call workflow method '{method.Name}' from inside step {context.StepId} of workflow " +
                $"{context.WorkflowId}: a step can run more than once, and each run would start another workflow. " +
                "Move the call into the workflow body.");

        return await CallChildWorkflowAsync(target, instanceName, method, args, context, ct).ConfigureAwait(false);
    }

    // A [Workflow] method called through the proxy in a body that this executor runs (issue #109): a child start at N
    // and a recorded wait at N+1, both taken now with one atomic add, so no other flow of the body takes an ID between
    // them; N+1 stays the call's even when the start is refused. The child's durable value, coerced to what the method
    // gives its caller (nothing for void, Task and ValueTask).
    private async Task<object?> CallChildWorkflowAsync(
        object target, string? instanceName, MethodInfo method, object?[] args, DbosContext context, CancellationToken ct)
    {
        var attribute = method.GetCustomAttribute<WorkflowAttribute>(inherit: true)!;
        var name = WorkflowRegistry.GetWorkflowName(attribute, method);
        var className = WorkflowRegistry.GetWorkflowClassName(target);
        var workflow = GetRegisteredWorkflow(name, className, instanceName)
            ?? throw new InvalidOperationException(
                $"Workflow '{name}' (class={className}, instance={instanceName}) is not registered.");

        if (RefusedAsAChild(workflow, context) is { } refusal)
            throw refusal;
        var functionId = context.ReserveFunctionIds(2);
        var handle = await StartChildWorkflowAsync<object?>(workflow, WithoutCancellationTokens(method, args), options: null, context, functionId, ct)
            .ConfigureAwait(false);
        var (live, admissionToken) = handle is WorkflowHandleTcs<object?> running
            ? (running.Live, running.AdmissionToken)
            : (null, null);
        var end = await AwaitRecordedEndAsync(context, functionId + 1, handle.WorkflowId, live, admissionToken, missingIsAnEnd: true, ct)
            .ConfigureAwait(false);
        var resultType = StepResultType(method);
        var value = end.Give(resultType ?? typeof(object), _serializer);
        return resultType is null ? null : value;
    }

    // A proxy call's arguments as its child gets them (issue #109): the call's CancellationToken is its caller's, for the
    // call's own start and wait, and never the child's. The child's inputs hold null in its slot (no serializer takes a
    // token), and its body gets CancellationToken.None: live, as reflection passes a null for a value type, and when it
    // is claimed again, through DecodeInputs.
    private static object?[] WithoutCancellationTokens(MethodInfo method, object?[] args)
    {
        var parameters = method.GetParameters();
        var durable = (object?[])args.Clone();
        for (var i = 0; i < parameters.Length && i < durable.Length; i++)
        {
            if (parameters[i].ParameterType == typeof(CancellationToken))
                durable[i] = null;
        }
        return durable;
    }

    // ── Step execution ────────────────────────────────────────────────────────

    private async Task<object?> ExecuteStepAsync(
        object target, MethodInfo method, object?[] args, CancellationToken ct)
    {
        var ctx = DbosContextHolder.Get()
            ?? throw new InvalidOperationException(
                "Steps can only be called from within a workflow execution context.");

        var workflowId = ctx.WorkflowId
            ?? throw new InvalidOperationException("WorkflowId is not set in the current context.");

        var functionId = ctx.GetAndIncrementFunctionId();
        var stepAttr = method.GetCustomAttribute<StepAttribute>()!;
        var functionName = string.IsNullOrEmpty(stepAttr.Name) ? method.Name : stepAttr.Name;

        // Check for a previously recorded result (idempotent replay)
        var prev = await _db.CheckStepExecutionAsync(workflowId, functionId, functionName, ct)
            .ConfigureAwait(false);

        // A checkpoint is read with the serializer that wrote it, recorded beside it. Its presence, not its payload,
        // says the step ran: a step that returned null recorded neither an output nor an error, and replays as null.
        if (prev is not null)
        {
            var reader = DbosSerializers.Named(prev.Serialization, _serializer)
                ?? throw new InvalidOperationException(
                    $"Step '{functionName}' (id={functionId}) of workflow {workflowId} was recorded with serialization '{prev.Serialization}', which this executor does not know.");

            if (prev.Error is not null)
            {
                var ex = reader.DeserializeException(prev.Error)
                    ?? new InvalidOperationException($"Step '{functionName}' (id={functionId}) previously failed.");
                throw ex;
            }

            // The step's declared result type: a portable checkpoint decodes to a JsonElement.
            var recorded = reader.Deserialize(prev.Output);
            return StepResultType(method) is { } resultType ? ArgumentCoercion.CoerceValue(recorded, resultType) : recorded;
        }

        // New results are written with the workflow row's serializer.
        var writer = ctx.RowSerializer ?? _serializer;

        // New step — execute with retry
        var maxAttempts = stepAttr.RetriesAllowed ? stepAttr.MaxAttempts : 1;
        var retryInterval = TimeSpan.FromSeconds(stepAttr.IntervalSeconds);
        var startTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Exception? lastException = null;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                ctx.SetStepFunctionId(functionId);
                object? rawOutput = method.Invoke(target, args);
                object? output = await UnwrapTaskAsync(rawOutput).ConfigureAwait(false);
                ctx.ResetStepFunctionId();

                var serializedOutput = writer.Serialize(output);
                var stepResult = new StepResult(workflowId, functionId, functionName,
                    Output: serializedOutput, Serialization: writer.Name);
                await _db.RecordStepResultAsync(stepResult, startTime, ctx.OwnerXid, ct).ConfigureAwait(false);

                return output;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is DbosWorkflowExecutionConflictException { IsTransient: true })
            {
                // A synchronous step body's: the same as below, once unwrapped.
                ExceptionDispatchInfo.Throw(tie.InnerException!);
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                lastException = tie.InnerException;
            }
            catch (DbosWorkflowOwnershipLostException)
            {
                // Not a failure of the step: this execution lost the workflow. It stops here, with no retry and no
                // error recorded, and the execution that owns the workflow records the step.
                throw;
            }
            catch (DbosWorkflowExecutionConflictException conflict) when (conflict.IsTransient)
            {
                // Not a failure of the step either: a child start's race between two database statements (here from
                // a child's live handle that the step awaits). No retry and no checkpoint, which would replay it as an
                // error after the recovery: the workflow stays PENDING for its recovery, which runs the step again.
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
            finally
            {
                ctx.ResetStepFunctionId();
            }

            if (attempt < maxAttempts)
                await Task.Delay(retryInterval, ct).ConfigureAwait(false);

            retryInterval = TimeSpan.FromTicks((long)(retryInterval.Ticks * stepAttr.BackOffRate));
        }

        // All attempts exhausted — record and rethrow
        var serializedError = writer.SerializeException(lastException!);
        var errorResult = new StepResult(workflowId, functionId, functionName,
            Error: serializedError, Serialization: writer.Name);
        await _db.RecordStepResultAsync(errorResult, startTime, ctx.OwnerXid, ct).ConfigureAwait(false);

        throw lastException!;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // What a step or workflow method gives its caller: T of Task<T> or ValueTask<T>, the return type of a synchronous
    // method, or null for a method that gives nothing.
    private static Type? StepResultType(MethodInfo method)
    {
        var returnType = method.ReturnType;
        if (returnType == typeof(void) || returnType == typeof(Task) || returnType == typeof(ValueTask))
            return null;
        if (returnType.IsGenericType
            && (returnType.GetGenericTypeDefinition() == typeof(Task<>) || returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)))
            return returnType.GetGenericArguments()[0];
        return returnType;
    }

    private static async Task<T> InvokeWorkflowAsync<T>(RegisteredWorkflow workflow, object?[]? args)
    {
        var rawReturn = workflow.WorkflowMethod.Invoke(workflow.Target, args);
        var unwrapped = await UnwrapTaskAsync(rawReturn).ConfigureAwait(false);
        return (T)unwrapped!;
    }

    private static async Task<object?> UnwrapTaskAsync(object? value)
    {
        if (value is null)
            return null;

        if (value is Task task)
        {
            await task.ConfigureAwait(false);

            var taskType = task.GetType();
            if (taskType.IsGenericType)
            {
                var resultProp = taskType.GetProperty("Result");
                return resultProp?.GetValue(task);
            }
            return null;
        }

        // A ValueTask or ValueTask<T> (issue #109: a proxy call gives T of ValueTask<T>, and nothing for ValueTask).
        if (value is ValueTask valueTask)
        {
            await valueTask.ConfigureAwait(false);
            return null;
        }
        var valueType = value.GetType();
        if (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            return await UnwrapTaskAsync(valueType.GetMethod(nameof(ValueTask<object>.AsTask))!.Invoke(value, null)).ConfigureAwait(false);

        return value;
    }

    // ── IAsyncDisposable ──────────────────────────────────────────────────────

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
