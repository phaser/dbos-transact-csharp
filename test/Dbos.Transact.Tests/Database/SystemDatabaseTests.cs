using System.Data;
using System.Data.Common;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Database;

public sealed class SystemDatabaseTests
{
    /// <summary>
    /// Minimal concrete SystemDatabase that delegates all DAO methods to always-throw stubs,
    /// but whose WorkflowDao can be overridden via constructor.
    /// </summary>
    private sealed class TestSystemDatabase(WorkflowDao workflowDao) : SystemDatabase
    {
        protected override WorkflowDao WorkflowDao { get; } = workflowDao;
        protected override StepsDao StepsDao { get; } = new NoOpStepsDao();
        protected override QueuesDao QueuesDao { get; } = new NoOpQueuesDao();
        protected override NotificationsDao NotificationsDao { get; } = new NoOpNotificationsDao();
        protected override SchedulesDao SchedulesDao { get; } = new NoOpSchedulesDao();
        protected override StreamsDao StreamsDao { get; } = new NoOpStreamsDao();
        protected override EventDispatchKvDao EventDispatchKvDao { get; } = new NoOpEventDispatchKvDao();

        protected override Task<DbConnection> OpenConnectionAsync(CancellationToken ct) =>
            throw new NotImplementedException();

        public override Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public override Task<IAsyncDisposable?> TryAcquireSchedulerLeaderLockAsync(string key, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }

    [Fact]
    public async Task GetWorkflowStatusAsync_DelegatesToWorkflowDao()
    {
        var expected = new WorkflowStatus(
            WorkflowId: "wf-1", Status: WorkflowState.Success, WorkflowName: "MyWorkflow",
            ClassName: null, InstanceName: null, AuthenticatedUser: null, AssumedRole: null,
            AuthenticatedRoles: null, Input: null, Output: null, Error: null, ExecutorId: null,
            CreatedAt: null, UpdatedAt: null, AppVersion: null, AppId: null,
            RecoveryAttempts: null, QueueName: null, Timeout: null, Deadline: null,
            StartedAt: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
            ForkedFrom: null, ParentWorkflowId: null, WasForkedFrom: null,
            DelayUntil: null, Serialization: null);
        var dao = new FixedWorkflowDao(expected);
        var db = new TestSystemDatabase(dao);

        var result = await db.GetWorkflowStatusAsync("wf-1");

        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task DbRetry_RetriesOnTransientFailure()
    {
        var dao = new FailThenSucceedWorkflowDao(failCount: 2);
        var db = new RetryableTestSystemDatabase(dao);

        // Should succeed despite 2 transient failures
        var result = await db.GetWorkflowStatusAsync("wf-1");
        Assert.NotNull(result);
        Assert.Equal(3, dao.CallCount);
    }

    // The wait for a workflow's result reads the row, then waits one poll interval on the system database's clock
    // before it reads again: no second read until that clock has moved the whole interval.
    [Fact]
    public async Task AwaitWorkflowResultAsync_ReadsAgainOnlyWhenItsClockMovesThePollInterval()
    {
        var dao = new FixedWorkflowDao(Status("wf-1", WorkflowState.Pending, output: null));
        var clock = new ManualClock();
        var db = new TestSystemDatabase(dao) { Clock = clock };
        var guard = TimeSpan.FromSeconds(30);

        var result = db.AwaitWorkflowResultAsync<int>("wf-1", DbosJsonSerializer.Instance);

        await clock.WhenArmedAsync(1).WaitAsync(guard);
        Assert.Equal(1, dao.Reads);
        clock.Advance(SystemDatabase.AwaitPollInterval - TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, dao.Reads);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await clock.WhenArmedAsync(1).WaitAsync(guard);
        Assert.Equal(2, dao.Reads);
        Assert.False(result.IsCompleted);

        dao.Status = Status("wf-1", WorkflowState.Success, output: DbosJsonSerializer.Instance.Serialize(42));
        clock.Advance(SystemDatabase.AwaitPollInterval);
        Assert.Equal(42, await result.WaitAsync(guard));
        Assert.Equal(3, dao.Reads);
    }

    // A data access class written for an earlier version still builds; a recorded wait through it is refused (issue #109).
    [Fact]
    public async Task AwaitRecordedEndAsync_ADaoWithoutRecordedWaitsRefusesIt()
    {
        var db = new TestSystemDatabase(new FixedWorkflowDao(null));

        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => db.AwaitRecordedEndAsync(Call(deadline: null), CancellationToken.None));
        Assert.Equal("FixedWorkflowDao does not support recorded waits.", ex.Message);
    }

    // A recorded wait is taken only under its parent's owner token, as a child start: without one it is refused before
    // any read, so no wait goes unfenced and no deadline cancels a row claimed since (issue #109).
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AwaitRecordedEndAsync_AWaitWithoutItsParentsTokenIsRefusedBeforeAnyRead(string? ownerXid)
    {
        var dao = new WaitingWorkflowDao();
        var db = new TestSystemDatabase(dao);

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => db.AwaitRecordedEndAsync(Call(deadline: 1) with { OwnerXid = ownerXid! }, CancellationToken.None));
        Assert.Contains("the parent's owner token is missing", ex.Message, StringComparison.Ordinal);
        Assert.Equal((0, 0, null), (dao.RecordReads, dao.Polls, dao.CancelledUnder));
    }

    // A recorded wait polls each poll interval, cut to the time left before its parent's deadline; at the deadline it
    // cancels its parent under its token (issue #109).
    [Fact]
    public async Task AwaitRecordedEndAsync_CutsItsLastDelayToItsParentsDeadline()
    {
        var dao = new WaitingWorkflowDao();
        var clock = new ManualClock();
        var db = new TestSystemDatabase(dao) { Clock = clock };
        var guard = TimeSpan.FromSeconds(30);

        var wait = db.AwaitRecordedEndAsync(Call(clock.GetUtcNow().ToUnixTimeMilliseconds() + 1500), CancellationToken.None);

        await clock.WhenArmedAsync(1).WaitAsync(guard);
        Assert.Equal(1, dao.Polls);
        clock.Advance(SystemDatabase.AwaitPollInterval);
        await clock.WhenArmedAsync(1).WaitAsync(guard);
        Assert.Equal(2, dao.Polls);

        clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.Equal(2, dao.Polls);
        Assert.Null(dao.CancelledUnder);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var ex = await Assert.ThrowsAsync<DbosWorkflowCancelledException>(() => wait.WaitAsync(guard));
        Assert.Equal("parent", ex.WorkflowId);
        Assert.Equal(3, dao.Polls);
        Assert.Equal("token", dao.CancelledUnder);
    }

    private static RecordedWaitCall Call(long? deadline) => new(
        "parent", 0, "token", deadline, "child", DbosJsonSerializer.Instance, Live: null, AdmissionToken: null, MissingIsAnEnd: false);

    private static WorkflowStatus Status(string workflowId, WorkflowState state, string? output) => new(
        WorkflowId: workflowId, Status: state, WorkflowName: "MyWorkflow",
        ClassName: null, InstanceName: null, AuthenticatedUser: null, AssumedRole: null,
        AuthenticatedRoles: null, Input: null, Output: output, Error: null, ExecutorId: null,
        CreatedAt: null, UpdatedAt: null, AppVersion: null, AppId: null,
        RecoveryAttempts: null, QueueName: null, Timeout: null, Deadline: null,
        StartedAt: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
        ForkedFrom: null, ParentWorkflowId: null, WasForkedFrom: null,
        DelayUntil: null, Serialization: null);

    // ── DAO stubs ─────────────────────────────────────────────────────────────

    // A parent PENDING under "token" that waits for a PENDING child; its cancel under the token succeeds.
    private sealed class WaitingWorkflowDao() : FixedWorkflowDao(null)
    {
        private int _polls;
        private int _recordReads;
        public int Polls => Volatile.Read(ref _polls);
        public int RecordReads => Volatile.Read(ref _recordReads);
        public string? CancelledUnder { get; private set; }

        public override Task<WaitRecordRead> ReadWaitRecordAsync(string p, int f, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _recordReads);
            return Task.FromResult(new WaitRecordRead("PENDING", "token", false));
        }

        public override Task<WaitPollRead> ReadWaitPollAsync(string p, string c, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _polls);
            return Task.FromResult(new WaitPollRead("PENDING", "token", "PENDING"));
        }

        public override Task<bool> CancelOwnedWorkflowAsync(string w, string x, CancellationToken ct = default)
        {
            CancelledUnder = x;
            return Task.FromResult(true);
        }
    }

    private class FixedWorkflowDao(WorkflowStatus? status) : WorkflowDao
    {
        private int _reads;

        public WorkflowStatus? Status { get; set; } = status;

        public int Reads => Volatile.Read(ref _reads);

        public override Task<WorkflowStatus?> GetWorkflowStatusAsync(string workflowId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult(Status);
        }

        public override Task<WorkflowInitResult> InitWorkflowStatusAsync(WorkflowStatusInternal i, int m, bool r, bool d, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordWorkflowOutputAsync(string w, string? o, string? x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordWorkflowErrorAsync(string w, string? e, string? x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<WorkflowClaim?> GetWorkflowClaimAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<bool> DeadLetterOwnedWorkflowAsync(string w, string x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<bool> CancelOwnedWorkflowAsync(string w, string x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> GetWorkflowSerializationAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> GetWorkflowInputsAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowStatus>> ListWorkflowsAsync(ListWorkflowsInput i, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput i, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(IReadOnlyList<string> e, string? v, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordChildWorkflowAsync(IDbConnection c, string w, int f, string ch, string? s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> CheckChildWorkflowAsync(string w, int f, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task CancelWorkflowsAsync(IReadOnlyList<string> w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task ResumeWorkflowsAsync(IReadOnlyList<string> w, string? q, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task DeleteWorkflowsAsync(IReadOnlyList<string> w, bool d, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string> ForkWorkflowAsync(string o, int s, ForkOptions f, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task TransitionDelayedWorkflowsAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class FailThenSucceedWorkflowDao(int failCount) : WorkflowDao
    {
        public int CallCount { get; private set; }

        public override Task<WorkflowStatus?> GetWorkflowStatusAsync(string workflowId, CancellationToken ct = default)
        {
            CallCount++;
            if (CallCount <= failCount)
                throw new TransientDbException("transient");
            var status = new WorkflowStatus(
                WorkflowId: workflowId, Status: WorkflowState.Success, WorkflowName: "Wf",
                ClassName: null, InstanceName: null, AuthenticatedUser: null, AssumedRole: null,
                AuthenticatedRoles: null, Input: null, Output: null, Error: null, ExecutorId: null,
                CreatedAt: null, UpdatedAt: null, AppVersion: null, AppId: null,
                RecoveryAttempts: null, QueueName: null, Timeout: null, Deadline: null,
                StartedAt: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
                ForkedFrom: null, ParentWorkflowId: null, WasForkedFrom: null,
                DelayUntil: null, Serialization: null);
            return Task.FromResult<WorkflowStatus?>(status);
        }

        public override Task<WorkflowInitResult> InitWorkflowStatusAsync(WorkflowStatusInternal i, int m, bool r, bool d, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordWorkflowOutputAsync(string w, string? o, string? x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordWorkflowErrorAsync(string w, string? e, string? x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<WorkflowClaim?> GetWorkflowClaimAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<bool> DeadLetterOwnedWorkflowAsync(string w, string x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<bool> CancelOwnedWorkflowAsync(string w, string x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> GetWorkflowSerializationAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> GetWorkflowInputsAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowStatus>> ListWorkflowsAsync(ListWorkflowsInput i, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput i, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(IReadOnlyList<string> e, string? v, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordChildWorkflowAsync(IDbConnection c, string w, int f, string ch, string? s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string?> CheckChildWorkflowAsync(string w, int f, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task CancelWorkflowsAsync(IReadOnlyList<string> w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task ResumeWorkflowsAsync(IReadOnlyList<string> w, string? q, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task DeleteWorkflowsAsync(IReadOnlyList<string> w, bool d, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<string> ForkWorkflowAsync(string o, int s, ForkOptions f, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task TransitionDelayedWorkflowsAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class TransientDbException(string message) : Exception(message);

    private sealed class RetryableTestSystemDatabase(WorkflowDao dao) : SystemDatabase
    {
        protected override WorkflowDao WorkflowDao { get; } = dao;
        protected override StepsDao StepsDao { get; } = new NoOpStepsDao();
        protected override QueuesDao QueuesDao { get; } = new NoOpQueuesDao();
        protected override NotificationsDao NotificationsDao { get; } = new NoOpNotificationsDao();
        protected override SchedulesDao SchedulesDao { get; } = new NoOpSchedulesDao();
        protected override StreamsDao StreamsDao { get; } = new NoOpStreamsDao();
        protected override EventDispatchKvDao EventDispatchKvDao { get; } = new NoOpEventDispatchKvDao();

        protected override Task<DbConnection> OpenConnectionAsync(CancellationToken ct) =>
            throw new NotImplementedException();

        public override Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public override Task<IAsyncDisposable?> TryAcquireSchedulerLeaderLockAsync(string key, CancellationToken ct = default) =>
            throw new NotImplementedException();

        protected override bool IsRetryable(Exception exception) => exception is TransientDbException;
    }

    // ── No-op DAO stubs for unused slots ─────────────────────────────────────

    private sealed class NoOpStepsDao : StepsDao
    {
        public override Task<StepResult?> CheckStepExecutionTxnAsync(IDbConnection c, string w, int f, string n, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task RecordStepResultTxnAsync(IDbConnection c, StepResult r, long s, long e, string? x, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<StepInfo>> ListWorkflowStepsAsync(string w, bool l, int? lim, int? o, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task SleepAsync(string w, int f, TimeSpan d, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpQueuesDao : QueuesDao
    {
        public override Task<bool> ClearQueueAssignmentAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<string>> GetQueuePartitionsAsync(string q, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<string>> GetAndStartQueuedWorkflowsAsync(Queue q, string e, string? v, string? p, string x, IReadOnlyCollection<WorkflowKey>? n, IReadOnlyCollection<string>? s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<string>> ReenqueueForRecoveryAsync(IReadOnlyList<string> e, string? v, string q, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpNotificationsDao : NotificationsDao
    {
        public override Task SendAsync(string w, int s, string d, object? m, string? t, string? id, string? ser, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task SendDirectAsync(string d, object? m, string? t, string? id, string? ser, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<object?> RecvAsync(string w, int s, int ts, string? t, TimeSpan? to, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task SetEventAsync(string w, int f, string k, object? m, bool a, string? ser, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<object?> GetEventAsync(string t, string k, TimeSpan? to, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<NotificationInfo?> GetNotificationInfoAsync(string w, string k, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpSchedulesDao : SchedulesDao
    {
        public override Task CreateScheduleAsync(WorkflowSchedule s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyList<WorkflowSchedule>> ListSchedulesAsync(IReadOnlyList<ScheduleStatus>? st, IReadOnlyList<string>? wn, IReadOnlyList<string>? sp, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<WorkflowSchedule?> GetScheduleAsync(string n, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task PauseScheduleAsync(string n, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task ResumeScheduleAsync(string n, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task UpdateScheduleLastFiredAtAsync(string n, DateTimeOffset l, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task DeleteScheduleAsync(string n, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task ApplySchedulesAsync(IReadOnlyList<WorkflowSchedule> s, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpStreamsDao : StreamsDao
    {
        public override Task WriteStreamFromStepAsync(string w, int f, string k, object? v, string? s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task WriteStreamFromWorkflowAsync(string w, int f, string k, object? v, string? s, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task CloseStreamAsync(string w, int f, string k, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<object?> ReadStreamAsync(string w, string k, int o, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<IReadOnlyDictionary<string, IReadOnlyList<object?>>> GetAllStreamEntriesAsync(string w, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpEventDispatchKvDao : EventDispatchKvDao
    {
        public override Task<ExternalState?> GetExternalStateAsync(string s, string w, string k, CancellationToken ct = default) => throw new NotImplementedException();
        public override Task<ExternalState> UpsertExternalStateAsync(ExternalState st, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
