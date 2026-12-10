using System.Reflection;
using Dbos.Transact.Context;
using Dbos.Transact.Database;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Execution;
using Dbos.Transact.Internal;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Execution;

// ── Shared workflow types ─────────────────────────────────────────────────────

file interface ITestStepService
{
    [Step]
    Task<int> AddOneAsync(int value);
}

// Separate interface that enables retries with zero delay for fast tests
file interface IRetryableStepService
{
    [Step(RetriesAllowed = true, MaxAttempts = 3, IntervalSeconds = 0)]
    Task<int> AddOneAsync(int value);
}

file sealed class TrackingStepService : ITestStepService
{
    public int InvocationCount { get; private set; }

    public Task<int> AddOneAsync(int value)
    {
        InvocationCount++;
        return Task.FromResult(value + 1);
    }
}

file sealed class FailThenSucceedStepService : IRetryableStepService
{
    private readonly int _failCount;
    private int _calls;

    public FailThenSucceedStepService(int failCount) => _failCount = failCount;

    public Task<int> AddOneAsync(int value)
    {
        _calls++;
        if (_calls <= _failCount)
            throw new InvalidOperationException($"transient failure #{_calls}");
        return Task.FromResult(value + 1);
    }
}

file sealed class AlwaysThrowStepService : ITestStepService
{
    public Task<int> AddOneAsync(int value) =>
        throw new InvalidOperationException("step always fails");
}

file sealed class WorkflowHost
{
    public ITestStepService Steps { get; }

    public WorkflowHost(ITestStepService steps) => Steps = steps;

    [Workflow]
    public Task<int> RunAsync(int n) => Steps.AddOneAsync(n);
}

file sealed class RetryableWorkflowHost
{
    public IRetryableStepService Steps { get; }

    public RetryableWorkflowHost(IRetryableStepService steps) => Steps = steps;

    [Workflow]
    public Task<int> RunAsync(int n) => Steps.AddOneAsync(n);
}

file static class WorkflowHostHelper
{
    private static readonly MethodInfo RunAsyncMethod =
        typeof(WorkflowHost).GetMethod(nameof(WorkflowHost.RunAsync))!;

    private static readonly MethodInfo RetryableRunAsyncMethod =
        typeof(RetryableWorkflowHost).GetMethod(nameof(RetryableWorkflowHost.RunAsync))!;

    public static RegisteredWorkflow BuildWorkflow(
        ITestStepService steps,
        string workflowName = "RunAsync",
        int maxRecoveryAttempts = 3)
    {
        var target = new WorkflowHost(steps);
        return new RegisteredWorkflow(
            WorkflowName: workflowName,
            ClassName: nameof(WorkflowHost),
            InstanceName: null,
            Target: target,
            WorkflowMethod: RunAsyncMethod,
            MaxRecoveryAttempts: maxRecoveryAttempts,
            SerializationStrategy: SerializationStrategy.Default);
    }

    public static RegisteredWorkflow BuildRetryableWorkflow(
        IRetryableStepService steps,
        string workflowName = "RunAsync",
        int maxRecoveryAttempts = 3)
    {
        var target = new RetryableWorkflowHost(steps);
        return new RegisteredWorkflow(
            WorkflowName: workflowName,
            ClassName: nameof(RetryableWorkflowHost),
            InstanceName: null,
            Target: target,
            WorkflowMethod: RetryableRunAsyncMethod,
            MaxRecoveryAttempts: maxRecoveryAttempts,
            SerializationStrategy: SerializationStrategy.Default);
    }
}

// A step service whose result shows which execution computed it.
file sealed class OffsetStepService : ITestStepService
{
    private readonly int _offset;
    private int _invocations;

    public OffsetStepService(int offset) => _offset = offset;

    public int InvocationCount => Volatile.Read(ref _invocations);

    public Task<int> AddOneAsync(int value)
    {
        Interlocked.Increment(ref _invocations);
        return Task.FromResult(value + _offset);
    }
}

file sealed class RecoveryGate
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

// Records its first step, then waits for the test before its second one (or before it returns, with no second step):
// an execution the test can hold inside a run.
file sealed class GatedWorkflowHost
{
    private readonly ITestStepService _steps;
    private readonly RecoveryGate _gate;
    private readonly bool _stepAfterGate;

    public GatedWorkflowHost(ITestStepService steps, RecoveryGate gate, bool stepAfterGate)
    {
        _steps = steps;
        _gate = gate;
        _stepAfterGate = stepAfterGate;
    }

    [Workflow]
    public async Task<int> RunAsync(int n)
    {
        var first = await _steps.AddOneAsync(n);
        _gate.Reached.TrySetResult();
        await _gate.Release.Task;
        return _stepAfterGate ? await _steps.AddOneAsync(first) : first;
    }
}

// As GatedWorkflowHost, with steps that may be retried.
file sealed class GatedRetryingWorkflowHost
{
    private readonly IRetryableStepService _steps;
    private readonly RecoveryGate _gate;

    public GatedRetryingWorkflowHost(IRetryableStepService steps, RecoveryGate gate)
    {
        _steps = steps;
        _gate = gate;
    }

    [Workflow]
    public async Task<int> RunAsync(int n)
    {
        var first = await _steps.AddOneAsync(n);
        _gate.Reached.TrySetResult();
        await _gate.Release.Task;
        return await _steps.AddOneAsync(first);
    }
}

file sealed class CountingRetryableStepService : IRetryableStepService
{
    private int _invocations;

    public int InvocationCount => Volatile.Read(ref _invocations);

    public Task<int> AddOneAsync(int value)
    {
        Interlocked.Increment(ref _invocations);
        return Task.FromResult(value + 1);
    }
}

// One "process": an executor with its own step service and gate, the gated workflow registered.
file sealed record RecoveryRunner(DbosExecutor Executor, OffsetStepService Steps, RecoveryGate Gate, RegisteredWorkflow Workflow)
{
    private static readonly MethodInfo GatedRunMethod =
        typeof(GatedWorkflowHost).GetMethod(nameof(GatedWorkflowHost.RunAsync))!;

    public static RecoveryRunner Start(
        SystemDatabase db, string executorId, string appVersion, int offset, int maxRecoveryAttempts = 3, bool stepAfterGate = true)
    {
        var steps = new OffsetStepService(offset);
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: executorId, appVersion: appVersion);
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(steps, null, executor.CreateInvocationHandler());
        var gate = new RecoveryGate();
        var workflow = new RegisteredWorkflow(
            WorkflowName: nameof(GatedWorkflowHost.RunAsync),
            ClassName: nameof(GatedWorkflowHost),
            InstanceName: null,
            Target: new GatedWorkflowHost(proxy, gate, stepAfterGate),
            WorkflowMethod: GatedRunMethod,
            MaxRecoveryAttempts: maxRecoveryAttempts,
            SerializationStrategy: SerializationStrategy.Default);
        executor.RegisterWorkflow(workflow);
        return new RecoveryRunner(executor, steps, gate, workflow);
    }

    // Enqueues the workflow on its own queue and claims it for this executor: a PENDING workflow of a queue.
    public async Task<string> ClaimedOnQueueAsync(SystemDatabase db, string queueName, int n)
    {
        var handle = await Executor.StartWorkflowAsync<int>(Workflow, args: [n], options: new StartWorkflowOptions { QueueName = queueName });
        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            new Queue(queueName), Executor.ExecutorId, Executor.LatestApplicationVersion, partitionKey: null);
        Assert.Equal([handle.WorkflowId], claimed);
        return handle.WorkflowId;
    }
}

// ── Shared test logic ─────────────────────────────────────────────────────────

file static class DbosExecutorTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // The Postgres tests share one schema: each recovery test has its own executor ID, version and queues.
    private static string Unique(string what) => $"{what}-{Guid.NewGuid():N}";

    private static async Task<WorkflowStatus> StatusAsync(SystemDatabase db, string workflowId) =>
        (await db.GetWorkflowStatusAsync(workflowId))!;

    // A row left PENDING by a direct start in a process that stopped.
    private static async Task<string> SeedPendingAsync(SystemDatabase db, string executorId, string appVersion)
    {
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            new WorkflowStatusInternal(
                WorkflowId: id, WorkflowName: nameof(GatedWorkflowHost.RunAsync), ClassName: nameof(GatedWorkflowHost),
                InstanceName: null, QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
                Delay: null, AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null,
                Inputs: DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }),
                ExecutorId: executorId, AppVersion: appVersion, AppId: null, Timeout: null, Deadline: null,
                ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name),
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return id;
    }

    public static async Task RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues(SystemDatabase db)
    {
        var executorId = Unique("dead");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1);
        var userQueue = Unique("user-q");

        var direct = await SeedPendingAsync(db, executorId, version);
        var queued = await runner.ClaimedOnQueueAsync(db, userQueue, 1);
        var cancelled = await runner.ClaimedOnQueueAsync(db, Unique("cancelled-q"), 2);
        await db.CancelWorkflowsAsync([cancelled]);
        var otherVersion = await SeedPendingAsync(db, executorId, Unique("v-other"));
        var otherExecutor = await SeedPendingAsync(db, Unique("alive"), version);

        // Launch scope: this executor's ID and version only.
        var recovered = await runner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None);

        Assert.Equal(new[] { direct, queued }.Order(), recovered.Order());
        var directStatus = await StatusAsync(db, direct);
        Assert.Equal(WorkflowState.Enqueued, directStatus.Status);
        Assert.Equal(Constants.DbosInternalQueue, directStatus.QueueName);
        var queuedStatus = await StatusAsync(db, queued);
        Assert.Equal(WorkflowState.Enqueued, queuedStatus.Status);
        Assert.Equal(userQueue, queuedStatus.QueueName);
        Assert.Equal(WorkflowState.Cancelled, (await StatusAsync(db, cancelled)).Status);
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, otherVersion)).Status);
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, otherExecutor)).Status);
        Assert.Equal(0, runner.Steps.InvocationCount); // recovery runs nothing itself

        // A second request finds nothing left to return.
        Assert.Empty(await runner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));

        // The admin server's and the Conductor's scope: every version.
        Assert.Equal([otherVersion], await runner.Executor.RecoverPendingWorkflowsAsync([executorId]));
        Assert.Equal(WorkflowState.Enqueued, (await StatusAsync(db, otherVersion)).Status);
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, otherExecutor)).Status);
    }

    // Two processes started with one executor ID (a misconfiguration) recover the same workflow while a stale
    // execution of it still runs. One recoverer returns it to its queue, one claim admits one runner, and the stale
    // execution records nothing: its next step is refused, so the result is the new owner's.
    public static async Task TwoRecoverersWithOneExecutorIdKeepOneRunAndFenceTheStaleOne(SystemDatabase db)
    {
        var executorId = Unique("twin");
        var version = Unique("v");
        var stale = RecoveryRunner.Start(db, executorId, version, offset: 100);
        var owner = RecoveryRunner.Start(db, executorId, version, offset: 1);
        owner.Gate.Release.SetResult();

        var staleHandle = await stale.Executor.StartWorkflowAsync<int>(stale.Workflow, args: [5]);
        var id = staleHandle.WorkflowId;
        await stale.Gate.Reached.Task.WaitAsync(Patience); // step 1 recorded: 105

        var recovered = await Task.WhenAll(
            stale.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None),
            owner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
        Assert.Single(recovered.SelectMany(ids => ids), r => r == id);

        var internalQueue = new Queue(Constants.DbosInternalQueue);
        var claims = await Task.WhenAll(
            db.GetAndStartQueuedWorkflowsAsync(internalQueue, executorId, version, partitionKey: null),
            db.GetAndStartQueuedWorkflowsAsync(internalQueue, executorId, version, partitionKey: null));
        Assert.Single(claims.SelectMany(ids => ids), c => c == id);

        // The stale execution goes on first and is refused at its next step, before the new owner runs.
        stale.Gate.Release.SetResult();
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(2, stale.Steps.InvocationCount);
        Assert.Single(await db.ListWorkflowStepsAsync(id, loadOutput: false, limit: null, offset: null));
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, id)).Status);

        await owner.Executor.ExecuteWorkflowByIdAsync(id, isRecoveryRequest: false, isDequeuedRequest: true, CancellationToken.None);
        var result = await db.AwaitWorkflowResultAsync<int>(id, DbosJsonSerializer.Instance).WaitAsync(Patience);

        Assert.Equal(106, result); // 105 recorded by the stale execution, + 1 by the owner; never 205
        Assert.Equal(1, owner.Steps.InvocationCount);
        Assert.Equal(WorkflowState.Success, (await StatusAsync(db, id)).Status);
    }

    // Recovery in the process where a stale execution still runs: the new execution, under its own token, is not
    // turned away as a duplicate of the stale one. It finishes the workflow; the stale one stops at its next step.
    public static async Task AWorkflowRecoveredWhileItsStaleExecutionRunsInTheSameProcessRunsAgain(SystemDatabase db)
    {
        var executorId = Unique("self");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1);

        var staleHandle = await runner.Executor.StartWorkflowAsync<int>(runner.Workflow, args: [5]);
        var id = staleHandle.WorkflowId;
        await runner.Gate.Reached.Task.WaitAsync(Patience);

        Assert.Equal([id], await runner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
        Assert.Equal(
            [id],
            await db.GetAndStartQueuedWorkflowsAsync(new Queue(Constants.DbosInternalQueue), executorId, version, partitionKey: null));
        await runner.Executor.ExecuteWorkflowByIdAsync(id, isRecoveryRequest: false, isDequeuedRequest: true, CancellationToken.None);
        runner.Gate.Release.SetResult();

        Assert.Equal(7, await db.AwaitWorkflowResultAsync<int>(id, DbosJsonSerializer.Instance).WaitAsync(Patience));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
    }

    // A stale execution whose next checkpoint is its outcome records no output: the workflow stays on its queue.
    public static async Task AStaleExecutionCannotRecordItsOutput(SystemDatabase db)
    {
        var executorId = Unique("stale");
        var version = Unique("v");
        var stale = RecoveryRunner.Start(db, executorId, version, offset: 1, stepAfterGate: false);

        var staleHandle = await stale.Executor.StartWorkflowAsync<int>(stale.Workflow, args: [5]);
        await stale.Gate.Reached.Task.WaitAsync(Patience);
        await stale.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None);
        stale.Gate.Release.SetResult();

        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
        var status = await StatusAsync(db, staleHandle.WorkflowId);
        Assert.Equal(WorkflowState.Enqueued, status.Status);
        Assert.Null(status.Output);
        Assert.Null(status.Error);
    }

    // Losing the workflow is not a failure of the step: a stale execution stops there, without retrying the step.
    public static async Task AStaleExecutionStopsAtItsNextStepWithoutRetryingIt(SystemDatabase db)
    {
        var executorId = Unique("stale");
        var version = Unique("v");
        var steps = new CountingRetryableStepService(); // MaxAttempts = 3
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: executorId, appVersion: version);
        var proxy = DbosProxyFactory.CreateProxy<IRetryableStepService>(steps, null, executor.CreateInvocationHandler());
        var gate = new RecoveryGate();
        var workflow = new RegisteredWorkflow(
            WorkflowName: nameof(GatedRetryingWorkflowHost.RunAsync), ClassName: nameof(GatedRetryingWorkflowHost),
            InstanceName: null, Target: new GatedRetryingWorkflowHost(proxy, gate),
            WorkflowMethod: typeof(GatedRetryingWorkflowHost).GetMethod(nameof(GatedRetryingWorkflowHost.RunAsync))!,
            MaxRecoveryAttempts: 3, SerializationStrategy: SerializationStrategy.Default);
        executor.RegisterWorkflow(workflow);

        var staleHandle = await executor.StartWorkflowAsync<int>(workflow, args: [5]);
        await gate.Reached.Task.WaitAsync(Patience);
        await executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None);
        gate.Release.SetResult();

        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(2, steps.InvocationCount); // step 1, and step 2 once
        Assert.Single(await db.ListWorkflowStepsAsync(staleHandle.WorkflowId, loadOutput: false, limit: null, offset: null));
    }

    // The database refuses a step result, an output and an error under a token the workflow no longer holds, and takes
    // them under the token it holds now.
    public static async Task WritesUnderALostOwnerTokenAreRefused(SystemDatabase db)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var id = Guid.NewGuid().ToString();
        var row = new WorkflowStatusInternal(
            WorkflowId: id, WorkflowName: nameof(GatedWorkflowHost.RunAsync), ClassName: nameof(GatedWorkflowHost),
            InstanceName: null, QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
            Delay: null, AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: null,
            ExecutorId: executorId, AppVersion: version, AppId: null, Timeout: null, Deadline: null,
            ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name);
        var first = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        var lost = first.OwnerXid;
        Assert.NotNull(lost);
        Assert.Equal([id], await db.ReenqueueForRecoveryAsync([executorId], version, Constants.DbosInternalQueue));

        var step = new StepResult(id, 1, "AddOneAsync", Output: "2", Serialization: DbosJsonSerializer.Instance.Name);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordStepResultAsync(step, 0, lost));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowOutputAsync(id, "2", lost));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowErrorAsync(id, "boom", lost));
        Assert.Empty(await db.ListWorkflowStepsAsync(id, loadOutput: false, limit: null, offset: null));
        var untouched = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Enqueued, untouched.Status);
        Assert.Null(untouched.Output);
        Assert.Null(untouched.Error);

        Assert.Equal([id], await db.GetAndStartQueuedWorkflowsAsync(new Queue(Constants.DbosInternalQueue), executorId, version, partitionKey: null));
        var owner = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: true);
        Assert.NotEqual(lost, owner.OwnerXid);
        await db.RecordStepResultAsync(step, 0, owner.OwnerXid);
        await db.RecordStepResultAsync(step, 0, owner.OwnerXid); // a step recorded twice by its owner stays one result
        await db.RecordWorkflowOutputAsync(id, "2", owner.OwnerXid);
        Assert.Single(await db.ListWorkflowStepsAsync(id, loadOutput: false, limit: null, offset: null));
        Assert.Equal(WorkflowState.Success, (await StatusAsync(db, id)).Status);
    }

    // A workflow cancelled after its claim and before its start is neither run nor overwritten.
    public static async Task AClaimedWorkflowCancelledBeforeItStartsIsNotRun(SystemDatabase db)
    {
        var runner = RecoveryRunner.Start(db, Unique("exec"), Unique("v"), offset: 1);
        runner.Gate.Release.SetResult();
        var id = await runner.ClaimedOnQueueAsync(db, Unique("q"), 5);
        await db.CancelWorkflowsAsync([id]);

        // The dequeue start as the queue service makes it. Its handle shows whether a body ran: a body would end with
        // the step's DbosWorkflowCancelledException (and write its error over the cancellation) before the handle ends.
        var handle = await runner.Executor.StartWorkflowAsync<int>(
            runner.Workflow, args: [5], options: new StartWorkflowOptions { WorkflowId = id }, isDequeuedRequest: true);
        await Assert.ThrowsAsync<DbosAwaitedWorkflowCancelledException>(() => handle.GetResultAsync().WaitAsync(Patience));

        Assert.Equal(0, runner.Steps.InvocationCount);
        Assert.Equal(WorkflowState.Cancelled, (await StatusAsync(db, id)).Status);
    }

    // The recovery and dequeue flags reach the dialect's init: each such start counts one attempt; a plain start of an
    // existing workflow counts none.
    public static async Task ARecoveryOrADequeueStartCountsOneAttempt(SystemDatabase db)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var id = await SeedPendingAsync(db, executorId, version);
        var row = new WorkflowStatusInternal(
            WorkflowId: id, WorkflowName: nameof(GatedWorkflowHost.RunAsync), ClassName: nameof(GatedWorkflowHost),
            InstanceName: null, QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
            Delay: null, AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: null,
            ExecutorId: executorId, AppVersion: version, AppId: null, Timeout: null, Deadline: null,
            ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name);
        Assert.Equal(1, (await StatusAsync(db, id)).RecoveryAttempts);

        var recovery = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: true, isDequeuedRequest: false);
        Assert.Equal(2, (await StatusAsync(db, id)).RecoveryAttempts);
        Assert.True(recovery.ShouldExecuteOnThisExecutor);

        var dequeue = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: true);
        Assert.Equal(3, (await StatusAsync(db, id)).RecoveryAttempts);
        Assert.NotEqual(recovery.OwnerXid, dequeue.OwnerXid); // each admitted start holds its own token

        var plain = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        Assert.Equal(3, (await StatusAsync(db, id)).RecoveryAttempts);
        Assert.False(plain.ShouldExecuteOnThisExecutor);
    }
    public static async Task WorkflowRunsToCompletion(SystemDatabase db)
    {
        var svc = new TrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: "test-exec");
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = WorkflowHostHelper.BuildWorkflow(proxy);

        var handle = await executor.StartWorkflowAsync<int>(rw, args: [5]);
        var result = await handle.GetResultAsync();

        Assert.Equal(6, result);
        Assert.Equal(1, svc.InvocationCount);
    }

    public static async Task WorkflowStep_Throws_ExceptionPropagated(SystemDatabase db)
    {
        var svc = new AlwaysThrowStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: "test-exec");
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = WorkflowHostHelper.BuildWorkflow(proxy);

        var handle = await executor.StartWorkflowAsync<int>(rw, args: [1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle.GetResultAsync());
    }

    public static async Task Workflow_DuplicateSubmission_ReturnsExistingResult(SystemDatabase db)
    {
        var svc = new TrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: "test-exec");
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(svc, null, executor.CreateInvocationHandler());
        var workflowId = Guid.NewGuid().ToString();
        var opts = new StartWorkflowOptions { WorkflowId = workflowId };

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // First submission — runs the workflow
        var rw1 = WorkflowHostHelper.BuildWorkflow(proxy);
        var handle1 = await executor.StartWorkflowAsync<int>(rw1, args: [10], options: opts);
        var result1 = await handle1.GetResultAsync(cts1.Token);
        Assert.Equal(11, result1);
        Assert.Equal(1, svc.InvocationCount);

        // Second submission with same ID — sees already-completed, returns DB poll handle
        var rw2 = WorkflowHostHelper.BuildWorkflow(proxy);
        var handle2 = await executor.StartWorkflowAsync<int>(rw2, args: [10], options: opts);
        var result2 = await handle2.GetResultAsync(cts2.Token);
        Assert.Equal(11, result2);
        Assert.Equal(1, svc.InvocationCount);
    }

    public static async Task WorkflowStep_WithRetries_EventuallySucceeds(SystemDatabase db)
    {
        var svc = new FailThenSucceedStepService(failCount: 2);
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: "test-exec");
        var proxy = DbosProxyFactory.CreateProxy<IRetryableStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = WorkflowHostHelper.BuildRetryableWorkflow(proxy);

        var handle = await executor.StartWorkflowAsync<int>(rw, args: [7]);
        var result = await handle.GetResultAsync();

        Assert.Equal(8, result);
    }
}

// ── Postgres ──────────────────────────────────────────────────────────────────

[Collection("Postgres")]
public sealed class PostgresDbosExecutorTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_exec_pg_test";

    private readonly PostgresFixture _fixture;

    public PostgresDbosExecutorTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private PostgresSystemDatabase OpenDb() => new(_fixture.ConnectionString, Schema);

    [Fact]
    public async Task WorkflowRunsToCompletion_ReturnsResult()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowRunsToCompletion(db);
    }

    [Fact]
    public async Task WorkflowStep_Throws_ExceptionPropagated()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowStep_Throws_ExceptionPropagated(db);
    }

    [Fact]
    public async Task Workflow_DuplicateSubmission_ReturnsExistingResult()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.Workflow_DuplicateSubmission_ReturnsExistingResult(db);
    }

    [Fact]
    public async Task WorkflowStep_WithRetries_EventuallySucceeds()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowStep_WithRetries_EventuallySucceeds(db);
    }

    [Fact]
    public async Task RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues(db);
    }

    [Fact]
    public async Task TwoRecoverersWithOneExecutorIdKeepOneRunAndFenceTheStaleOne()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.TwoRecoverersWithOneExecutorIdKeepOneRunAndFenceTheStaleOne(db);
    }

    [Fact]
    public async Task AClaimedWorkflowCancelledBeforeItStartsIsNotRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimedWorkflowCancelledBeforeItStartsIsNotRun(db);
    }

    [Fact]
    public async Task ARecoveryOrADequeueStartCountsOneAttempt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARecoveryOrADequeueStartCountsOneAttempt(db);
    }

    [Fact]
    public async Task AWorkflowRecoveredWhileItsStaleExecutionRunsInTheSameProcessRunsAgain()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AWorkflowRecoveredWhileItsStaleExecutionRunsInTheSameProcessRunsAgain(db);
    }

    [Fact]
    public async Task AStaleExecutionStopsAtItsNextStepWithoutRetryingIt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleExecutionStopsAtItsNextStepWithoutRetryingIt(db);
    }

    [Fact]
    public async Task WritesUnderALostOwnerTokenAreRefused()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WritesUnderALostOwnerTokenAreRefused(db);
    }

    [Fact]
    public async Task AStaleExecutionCannotRecordItsOutput()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleExecutionCannotRecordItsOutput(db);
    }
}

// ── SQLite ────────────────────────────────────────────────────────────────────

public sealed class SqliteDbosExecutorTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    private SqliteSystemDatabase OpenDb() => new(_fixture.ConnectionString);

    [Fact]
    public async Task WorkflowRunsToCompletion_ReturnsResult()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowRunsToCompletion(db);
    }

    [Fact]
    public async Task WorkflowStep_Throws_ExceptionPropagated()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowStep_Throws_ExceptionPropagated(db);
    }

    [Fact]
    public async Task Workflow_DuplicateSubmission_ReturnsExistingResult()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.Workflow_DuplicateSubmission_ReturnsExistingResult(db);
    }

    [Fact]
    public async Task WorkflowStep_WithRetries_EventuallySucceeds()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WorkflowStep_WithRetries_EventuallySucceeds(db);
    }

    [Fact]
    public async Task RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues(db);
    }

    [Fact]
    public async Task TwoRecoverersWithOneExecutorIdKeepOneRunAndFenceTheStaleOne()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.TwoRecoverersWithOneExecutorIdKeepOneRunAndFenceTheStaleOne(db);
    }

    [Fact]
    public async Task AClaimedWorkflowCancelledBeforeItStartsIsNotRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimedWorkflowCancelledBeforeItStartsIsNotRun(db);
    }

    [Fact]
    public async Task ARecoveryOrADequeueStartCountsOneAttempt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARecoveryOrADequeueStartCountsOneAttempt(db);
    }

    [Fact]
    public async Task AWorkflowRecoveredWhileItsStaleExecutionRunsInTheSameProcessRunsAgain()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AWorkflowRecoveredWhileItsStaleExecutionRunsInTheSameProcessRunsAgain(db);
    }

    [Fact]
    public async Task AStaleExecutionStopsAtItsNextStepWithoutRetryingIt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleExecutionStopsAtItsNextStepWithoutRetryingIt(db);
    }

    [Fact]
    public async Task WritesUnderALostOwnerTokenAreRefused()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.WritesUnderALostOwnerTokenAreRefused(db);
    }

    [Fact]
    public async Task AStaleExecutionCannotRecordItsOutput()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleExecutionCannotRecordItsOutput(db);
    }
}

// ── Public surface ────────────────────────────────────────────────────────────

public sealed class DbosExecutorPublicSurfaceTests
{
    // The recovery flag reaches the database through an internal method only; the public start keeps its signature.
    [Fact]
    public void StartWorkflowAsyncKeepsItsOriginalPublicSignature()
    {
        var method = Assert.Single(
            typeof(DbosExecutor).GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.Name == nameof(DbosExecutor.StartWorkflowAsync));

        Assert.Equal(
            new[]
            {
                (typeof(RegisteredWorkflow), "workflow"),
                (typeof(object[]), "args"),
                (typeof(StartWorkflowOptions), "options"),
                (typeof(WorkflowInfo), "parent"),
                (typeof(bool), "isDequeuedRequest"),
                (typeof(CancellationToken), "ct"),
            },
            method.GetParameters().Select(p => (p.ParameterType, p.Name!)));
        Assert.False(method.GetParameters()[0].HasDefaultValue);
        Assert.All(method.GetParameters().Skip(1), p => Assert.True(p.HasDefaultValue));
    }
}
