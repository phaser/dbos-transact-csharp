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

// A step that waits for the test inside itself, after it was admitted and before its result is recorded: an execution
// the test can hold in the middle of a step.
file sealed class GatedStepService : ITestStepService
{
    public RecoveryGate Gate { get; } = new();

    public async Task<int> AddOneAsync(int value)
    {
        Gate.Reached.TrySetResult();
        await Gate.Release.Task;
        return value + 1;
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

file interface INullableStepService
{
    [Step]
    Task<string?> FindAsync(int value);
}

// Finds nothing: its step returns null. Counts its runs.
file sealed class FindsNothingStepService : INullableStepService
{
    private int _invocations;

    public int InvocationCount => Volatile.Read(ref _invocations);

    public Task<string?> FindAsync(int value)
    {
        Interlocked.Increment(ref _invocations);
        return Task.FromResult<string?>(null);
    }
}

// Runs a step that returns null, then waits for the test before it returns.
file sealed class GatedNullStepWorkflowHost
{
    private readonly INullableStepService _steps;
    private readonly RecoveryGate _gate;

    public GatedNullStepWorkflowHost(INullableStepService steps, RecoveryGate gate)
    {
        _steps = steps;
        _gate = gate;
    }

    [Workflow]
    public async Task<string> RunAsync(int n)
    {
        var found = await _steps.FindAsync(n);
        _gate.Reached.TrySetResult();
        await _gate.Release.Task;
        return found ?? "nothing";
    }
}

// A caller's serializer that counts what it decodes: an output or error must never reach it in another format.
file sealed class DecodeCountingSerializer : IDbosSerializer
{
    private int _decodes;

    public int Decodes => Volatile.Read(ref _decodes);

    public string Name => DbosJsonSerializer.SerializerName;

    public string? Serialize(object? value) => DbosJsonSerializer.Instance.Serialize(value);

    public object? Deserialize(string? text)
    {
        Interlocked.Increment(ref _decodes);
        return 7;
    }

    public string? SerializeException(Exception? exception) => DbosJsonSerializer.Instance.SerializeException(exception);

    public Exception? DeserializeException(string? text)
    {
        Interlocked.Increment(ref _decodes);
        return new InvalidOperationException("decoded");
    }
}

// The JSON serializer under another codec name: rows it writes are read only by executors configured with it.
file sealed class RenamedJsonSerializer(string name) : IDbosSerializer
{
    public string Name => name;

    public string? Serialize(object? value) => DbosJsonSerializer.Instance.Serialize(value);

    public object? Deserialize(string? text) => DbosJsonSerializer.Instance.Deserialize(text);

    public string? SerializeException(Exception? exception) => DbosJsonSerializer.Instance.SerializeException(exception);

    public Exception? DeserializeException(string? text) => DbosJsonSerializer.Instance.DeserializeException(text);
}

// One "process": an executor with its own step service and gate, the gated workflow registered.
file sealed record RecoveryRunner(DbosExecutor Executor, OffsetStepService Steps, RecoveryGate Gate, RegisteredWorkflow Workflow)
{
    private static readonly MethodInfo GatedRunMethod =
        typeof(GatedWorkflowHost).GetMethod(nameof(GatedWorkflowHost.RunAsync))!;

    public static RecoveryRunner Start(
        SystemDatabase db, string executorId, string? appVersion, int offset, int maxRecoveryAttempts = 3, bool stepAfterGate = true,
        IDbosSerializer? serializer = null)
    {
        var steps = new OffsetStepService(offset);
        var executor = new DbosExecutor(db, serializer ?? DbosJsonSerializer.Instance, executorId: executorId, appVersion: appVersion);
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

    // Enqueues the workflow on its own queue and claims it for this executor, as its queue service does: a PENDING
    // workflow of a queue, held by the claim's token.
    public async Task<(string Id, string Token)> ClaimedOnQueueAsync(SystemDatabase db, string queueName, int n)
    {
        var handle = await Executor.StartWorkflowAsync<int>(Workflow, args: [n], options: new StartWorkflowOptions { QueueName = queueName });
        var token = Guid.NewGuid().ToString();
        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            new Queue(queueName), Executor.ExecutorId, Executor.LatestApplicationVersion, partitionKey: null, token,
            Executor.RegisteredWorkflowKeys, Executor.KnownSerializations);
        Assert.Equal([handle.WorkflowId], claimed);
        return (handle.WorkflowId, token);
    }

    // An ENQUEUED row of the gated workflow on a queue, with inputs written as another process (or runtime) wrote them.
    public async Task<string> EnqueuedRowAsync(SystemDatabase db, string queueName, string? inputs, string serialization)
    {
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            new WorkflowStatusInternal(
                WorkflowId: id, WorkflowName: Workflow.WorkflowName, ClassName: Workflow.ClassName, InstanceName: null,
                QueueName: queueName, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
                AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: inputs,
                ExecutorId: Executor.ExecutorId, AppVersion: Executor.LatestApplicationVersion, AppId: null,
                Timeout: null, Deadline: null, ParentWorkflowId: null, Serialization: serialization),
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return id;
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
    private static async Task<string> SeedPendingAsync(
        SystemDatabase db, string executorId, string? appVersion, string workflowName = nameof(GatedWorkflowHost.RunAsync)) =>
        (await SeedOwnedAsync(db, executorId, appVersion, workflowName)).Id;

    // As SeedPendingAsync, with the owner token of the start that wrote it.
    private static async Task<(string Id, string Token)> SeedOwnedAsync(
        SystemDatabase db, string executorId, string? appVersion, string workflowName = nameof(GatedWorkflowHost.RunAsync))
    {
        var id = Guid.NewGuid().ToString();
        var start = await db.InitWorkflowStatusAsync(
            DirectStart(id, executorId, appVersion) with { WorkflowName = workflowName },
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return (id, start.OwnerXid!);
    }

    // The start record of a direct (unqueued) start of the gated workflow with 5.
    private static WorkflowStatusInternal DirectStart(string id, string executorId, string? appVersion) =>
        new(
            WorkflowId: id, WorkflowName: nameof(GatedWorkflowHost.RunAsync), ClassName: nameof(GatedWorkflowHost),
            InstanceName: null, QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null,
            Delay: null, AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null,
            Inputs: DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }),
            ExecutorId: executorId, AppVersion: appVersion, AppId: null, Timeout: null, Deadline: null,
            ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name);

    // An ENQUEUED row of any workflow name and class on a queue, written as another process (or runtime) wrote it.
    private static async Task<string> EnqueuedRowAsync(
        SystemDatabase db, DbosExecutor executor, string queueName, string workflowName, string className, string? inputs)
    {
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            DirectStart(id, executor.ExecutorId, executor.LatestApplicationVersion) with
            {
                WorkflowName = workflowName,
                ClassName = className,
                QueueName = queueName,
                Inputs = inputs,
            },
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return id;
    }

    // Claims a queue's rows as the executor's queue service does: only what it registered and reads.
    private static Task<IReadOnlyList<string>> ClaimAsync(SystemDatabase db, DbosExecutor executor, Queue queue, string token) =>
        db.GetAndStartQueuedWorkflowsAsync(
            queue, executor.ExecutorId, executor.LatestApplicationVersion, partitionKey: null, token,
            executor.RegisteredWorkflowKeys, executor.KnownSerializations);

    public static async Task RecoveryReturnsOnlyPendingWorkflowsOfItsScopeToTheirQueues(SystemDatabase db)
    {
        var executorId = Unique("dead");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1);
        var userQueue = Unique("user-q");

        var direct = await SeedPendingAsync(db, executorId, version);
        var (queued, _) = await runner.ClaimedOnQueueAsync(db, userQueue, 1);
        var (cancelled, _) = await runner.ClaimedOnQueueAsync(db, Unique("cancelled-q"), 2);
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
        string[] tokens = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
        var claims = await Task.WhenAll(
            db.GetAndStartQueuedWorkflowsAsync(internalQueue, executorId, version, partitionKey: null, tokens[0], stale.Executor.RegisteredWorkflowKeys, stale.Executor.KnownSerializations),
            db.GetAndStartQueuedWorkflowsAsync(internalQueue, executorId, version, partitionKey: null, tokens[1], owner.Executor.RegisteredWorkflowKeys, owner.Executor.KnownSerializations));
        Assert.Single(claims.SelectMany(ids => ids), c => c == id);
        var token = claims[0].Contains(id) ? tokens[0] : tokens[1];

        // The stale execution goes on first and is refused at its next step, before the new owner runs.
        stale.Gate.Release.SetResult();
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(2, stale.Steps.InvocationCount);
        Assert.Single(await db.ListWorkflowStepsAsync(id, loadOutput: false, limit: null, offset: null));
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, id)).Status);

        Assert.NotNull(await owner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None));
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
        var token = Guid.NewGuid().ToString();
        Assert.Equal(
            [id],
            await db.GetAndStartQueuedWorkflowsAsync(
                new Queue(Constants.DbosInternalQueue), executorId, version, partitionKey: null, token, runner.Executor.RegisteredWorkflowKeys, runner.Executor.KnownSerializations));
        Assert.NotNull(await runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None));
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
        // The re-enqueue itself revoked the token, before any new claim: the provider's claim read shows none.
        var requeued = await db.GetWorkflowClaimAsync(id);
        Assert.Equal(WorkflowState.Enqueued, requeued!.Status);
        Assert.Null(requeued.OwnerXid);

        var step = new StepResult(id, 1, "AddOneAsync", Output: "2", Serialization: DbosJsonSerializer.Instance.Name);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordStepResultAsync(step, 0, lost));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowOutputAsync(id, "2", lost));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowErrorAsync(id, "boom", lost));
        Assert.Empty(await db.ListWorkflowStepsAsync(id, loadOutput: false, limit: null, offset: null));
        var untouched = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Enqueued, untouched.Status);
        Assert.Null(untouched.Output);
        Assert.Null(untouched.Error);

        var token = Guid.NewGuid().ToString();
        Assert.Equal([id], await db.GetAndStartQueuedWorkflowsAsync(
            new Queue(Constants.DbosInternalQueue), executorId, version, partitionKey: null, token,
            [WorkflowKey.Of(nameof(GatedWorkflowHost.RunAsync), nameof(GatedWorkflowHost), null)]));
        var owner = await db.StartClaimedWorkflowAsync(id, token, maxRetries: 100);
        Assert.NotNull(owner);
        Assert.True(owner.ShouldExecuteOnThisExecutor);
        Assert.Equal(token, owner.OwnerXid); // the claim installed it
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
        var (id, token) = await runner.ClaimedOnQueueAsync(db, Unique("q"), 5);
        await db.CancelWorkflowsAsync([id]);

        // The start as the queue service makes it, under the claim's token. It returns the handle of a body it started.
        Assert.Null(await runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None));

        // The public dequeue start runs no cancelled row either. Its handle shows whether a body ran: a body would end
        // with the step's DbosWorkflowCancelledException before the handle ends.
        var handle = await runner.Executor.StartWorkflowAsync<int>(
            runner.Workflow, args: [5], options: new StartWorkflowOptions { WorkflowId = id }, isDequeuedRequest: true);
        await Assert.ThrowsAsync<DbosAwaitedWorkflowCancelledException>(() => handle.GetResultAsync().WaitAsync(Patience));

        Assert.Equal(0, runner.Steps.InvocationCount);
        Assert.Equal(WorkflowState.Cancelled, (await StatusAsync(db, id)).Status);
    }

    // A claims a workflow and pauses before it starts it. B, a process with the same executor ID, recovers it, claims it
    // again and starts it. A resumes: its claim's token is no longer the row's, so it starts nothing. One body runs.
    public static async Task AClaimPausedPastARecoveryAndANewClaimStartsNothing(SystemDatabase db)
    {
        var executorId = Unique("paused");
        var version = Unique("v");
        var a = RecoveryRunner.Start(db, executorId, version, offset: 100);
        var b = RecoveryRunner.Start(db, executorId, version, offset: 1);
        var queue = new Queue(Unique("q"));
        var handle = await a.Executor.StartWorkflowAsync<int>(a.Workflow, args: [5], options: new StartWorkflowOptions { QueueName = queue.Name });
        var id = handle.WorkflowId;

        var tokenA = Guid.NewGuid().ToString();
        Assert.Equal([id], await db.GetAndStartQueuedWorkflowsAsync(
            queue, executorId, version, partitionKey: null, tokenA, a.Executor.RegisteredWorkflowKeys, a.Executor.KnownSerializations));
        // A pauses here.

        Assert.Equal([id], await b.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
        var tokenB = Guid.NewGuid().ToString();
        Assert.Equal([id], await db.GetAndStartQueuedWorkflowsAsync(
            queue, executorId, version, partitionKey: null, tokenB, b.Executor.RegisteredWorkflowKeys, b.Executor.KnownSerializations));
        var run = await b.Executor.ExecuteClaimedWorkflowAsync(id, tokenB, CancellationToken.None);
        Assert.NotNull(run);
        await b.Gate.Reached.Task.WaitAsync(Patience);

        // A resumes.
        Assert.Null(await a.Executor.ExecuteClaimedWorkflowAsync(id, tokenA, CancellationToken.None));

        b.Gate.Release.SetResult();
        Assert.Equal(7, Assert.IsType<int>(await run.GetResultAsync().WaitAsync(Patience)));
        Assert.Equal(0, a.Steps.InvocationCount);
        Assert.False(a.Gate.Reached.Task.IsCompleted);
        Assert.Equal(2, b.Steps.InvocationCount);
        var status = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Success, status.Status);
        Assert.Equal(2, status.RecoveryAttempts); // one per claim

        // A claim is good for one start while its row is PENDING: once the workflow finished, its token starts nothing.
        Assert.Null(await b.Executor.ExecuteClaimedWorkflowAsync(id, tokenB, CancellationToken.None));
        Assert.Equal(2, b.Steps.InvocationCount);
    }

    // A cancel revokes the ownership of the execution that runs the workflow: the step it finishes after the cancel is
    // refused, its outcome too, and the cancellation stands.
    public static async Task ACancelledLiveBodyRecordsNothingMore(SystemDatabase db)
    {
        var steps = new GatedStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: Unique("exec"), appVersion: Unique("v"));
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(steps, null, executor.CreateInvocationHandler());
        var workflow = WorkflowHostHelper.BuildWorkflow(proxy);
        executor.RegisterWorkflow(workflow);

        var handle = await executor.StartWorkflowAsync<int>(workflow, args: [5]);
        await steps.Gate.Reached.Task.WaitAsync(Patience); // inside its step, admitted before the cancel
        await db.CancelWorkflowsAsync([handle.WorkflowId]);
        steps.Gate.Release.SetResult();

        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => handle.GetResultAsync().WaitAsync(Patience));
        var status = await StatusAsync(db, handle.WorkflowId);
        Assert.Equal(WorkflowState.Cancelled, status.Status);
        Assert.Null(status.Output);
        Assert.Null(status.Error);
        Assert.Empty(await db.ListWorkflowStepsAsync(handle.WorkflowId, loadOutput: false, limit: null, offset: null));
    }

    // A write under an owner token needs the row PENDING under that token. A cancel clears the token, so a resume to
    // PENDING does not give it back; and once the owner recorded the outcome, the token records nothing more.
    public static async Task FencedWritesNeedThePendingRowAndItsToken(SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var step = (string id) => new StepResult(id, 1, "AddOneAsync", Output: "2", Serialization: DbosJsonSerializer.Instance.Name);

        var (resumed, revoked) = await SeedOwnedAsync(db, executorId, version);
        await db.CancelWorkflowsAsync([resumed]);
        await pendingWithNoToken(resumed);
        Assert.Equal(WorkflowState.Pending, (await StatusAsync(db, resumed)).Status);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordStepResultAsync(step(resumed), 0, revoked));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowOutputAsync(resumed, "2", revoked));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowErrorAsync(resumed, "boom", revoked));
        Assert.False(await db.CancelOwnedWorkflowAsync(resumed, revoked));
        var untouched = await StatusAsync(db, resumed);
        Assert.Equal(WorkflowState.Pending, untouched.Status);
        Assert.Null(untouched.Output);
        Assert.Null(untouched.Error);
        Assert.Empty(await db.ListWorkflowStepsAsync(resumed, loadOutput: false, limit: null, offset: null));

        var (finished, owner) = await SeedOwnedAsync(db, executorId, version);
        await db.RecordWorkflowOutputAsync(finished, "2", owner);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordStepResultAsync(step(finished), 0, owner));
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => db.RecordWorkflowErrorAsync(finished, "boom", owner));
        Assert.False(await db.CancelOwnedWorkflowAsync(finished, owner));
        var done = await StatusAsync(db, finished);
        Assert.Equal(WorkflowState.Success, done.Status);
        Assert.Null(done.Error);
        Assert.Empty(await db.ListWorkflowStepsAsync(finished, loadOutput: false, limit: null, offset: null));
    }

    // Inputs that do not decode are a data error: the claimed workflow fails with its cause (here a csharp_stj value
    // with no type name), under the claim's token. A cancellation since the claim stands: its dispatch error is refused.
    public static async Task AClaimedWorkflowWhoseInputsDoNotDecodeFailsWithItsCause(SystemDatabase db)
    {
        var runner = RecoveryRunner.Start(db, Unique("exec"), Unique("v"), offset: 1);
        var queue = new Queue(Unique("q"));
        var bad = await runner.EnqueuedRowAsync(db, queue.Name, "{}", DbosJsonSerializer.SerializerName);
        var cancelled = await runner.EnqueuedRowAsync(db, queue.Name, "{}", DbosJsonSerializer.SerializerName);
        var token = Guid.NewGuid().ToString();
        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            queue, runner.Executor.ExecutorId, runner.Executor.LatestApplicationVersion, partitionKey: null, token,
            runner.Executor.RegisteredWorkflowKeys, runner.Executor.KnownSerializations);
        Assert.Equal(new[] { bad, cancelled }.Order(), claimed.Order());
        await db.CancelWorkflowsAsync([cancelled]);

        Assert.Null(await runner.Executor.ExecuteClaimedWorkflowAsync(bad, token, CancellationToken.None));
        var failed = await StatusAsync(db, bad);
        Assert.Equal(WorkflowState.Error, failed.Status);
        Assert.Contains(nameof(DbosWorkflowInputsException), failed.Error!.SerializedError);
        Assert.Contains(nameof(ArgumentNullException), failed.Error.SerializedError); // the cause, kept

        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(
            () => runner.Executor.ExecuteClaimedWorkflowAsync(cancelled, token, CancellationToken.None));
        var stands = await StatusAsync(db, cancelled);
        Assert.Equal(WorkflowState.Cancelled, stands.Status);
        Assert.Null(stands.Error);
        Assert.Equal(0, runner.Steps.InvocationCount);
    }

    // A launch with no AppVersion returns its workflows of every version to their queues. Its claims take only what it
    // has registered: a row of a workflow it does not have stays ENQUEUED for an executor that has it, and never fails
    // here.
    public static async Task AVersionlessExecutorLeavesARowItCannotRunEnqueued(SystemDatabase db)
    {
        var executorId = Unique("versionless");
        var runner = RecoveryRunner.Start(db, executorId, appVersion: null, offset: 1);
        runner.Gate.Release.SetResult();
        var foreign = await SeedPendingAsync(db, executorId, appVersion: null, workflowName: "NotRegisteredHere");
        var own = await SeedPendingAsync(db, executorId, appVersion: null);

        var recovered = await runner.Executor.RecoverPendingWorkflowsAsync([executorId], appVersion: null, CancellationToken.None);
        Assert.Equal(new[] { foreign, own }.Order(), recovered.Order());

        var token = Guid.NewGuid().ToString();
        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            new Queue(Constants.DbosInternalQueue), executorId, appVersion: null, partitionKey: null, token,
            runner.Executor.RegisteredWorkflowKeys, runner.Executor.KnownSerializations);
        Assert.Contains(own, claimed);
        Assert.DoesNotContain(foreign, claimed);
        Assert.NotNull(await runner.Executor.ExecuteClaimedWorkflowAsync(own, token, CancellationToken.None));
        Assert.Equal(7, await db.AwaitWorkflowResultAsync<int>(own, DbosJsonSerializer.Instance).WaitAsync(Patience));

        var waiting = await StatusAsync(db, foreign);
        Assert.Equal(WorkflowState.Enqueued, waiting.Status);
        Assert.Equal(1, waiting.RecoveryAttempts);
        Assert.Null(waiting.Error);

        // The Postgres tests share one schema: the row waits on the shared internal queue, with no version, for an
        // executor that has its workflow. No other test has one; it leaves the queue now all the same.
        await db.CancelWorkflowsAsync([foreign]);
    }

    // A portable row (written by another runtime) run by a csharp_stj executor: its recorded portable checkpoint is read
    // with the portable serializer, and its new step result and its output are written in the row's portable format,
    // not as csharp_stj envelopes under a portable tag.
    public static async Task APortableRowKeepsItsSerializationWhenACsharpStjExecutorRunsIt(SystemDatabase db)
    {
        var runner = RecoveryRunner.Start(db, Unique("exec"), Unique("v"), offset: 1); // a csharp_stj executor
        runner.Gate.Release.SetResult();
        var portable = DbosPortableSerializer.Instance;
        var queue = new Queue(Unique("q"));
        var id = await runner.EnqueuedRowAsync(db, queue.Name, portable.Serialize(new object?[] { 5 }), portable.Name);
        // The other runtime ran the first step before it stopped: 5 + 100, an offset this executor's steps never add.
        await db.RecordStepResultAsync(
            new StepResult(id, 0, nameof(ITestStepService.AddOneAsync), Output: portable.Serialize(105), Serialization: portable.Name),
            0, ownerXid: null);

        var token = Guid.NewGuid().ToString();
        Assert.Equal([id], await db.GetAndStartQueuedWorkflowsAsync(
            queue, runner.Executor.ExecutorId, runner.Executor.LatestApplicationVersion, partitionKey: null, token,
            runner.Executor.RegisteredWorkflowKeys, runner.Executor.KnownSerializations));
        var run = await runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None);
        Assert.NotNull(run);
        Assert.Equal(106, Assert.IsType<int>(await run.GetResultAsync().WaitAsync(Patience)));
        Assert.Equal(1, runner.Steps.InvocationCount); // the second step only: the first one was replayed

        var status = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Success, status.Status);
        Assert.Equal(portable.Name, status.Serialization);
        Assert.Equal(portable.Serialize(106), status.Output as string);
        var recorded = await db.ListWorkflowStepsAsync(id, loadOutput: true, limit: null, offset: null);
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, s => Assert.Equal(portable.Name, s.Serialization));
        Assert.Equal(portable.Serialize(106), recorded[1].Output as string);
        Assert.Equal(106, await db.AwaitWorkflowResultAsync<int>(id, DbosJsonSerializer.Instance).WaitAsync(Patience));
    }

    // The recovery and dequeue flags reach the dialect's init. A flagged start takes a PENDING row that holds no owner
    // token (a resumed one here) and counts one attempt. It never takes a row that holds a token: it counts nothing and
    // does not execute. A plain start of an existing workflow counts none.
    public static async Task ARecoveryOrADequeueStartTakesOnlyAPendingRowWithNoToken(SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var (id, first) = await SeedOwnedAsync(db, executorId, version);
        var row = DirectStart(id, executorId, version);
        async Task AssertHeldAsync(string? token, int attempts)
        {
            var claim = await db.GetWorkflowClaimAsync(id);
            Assert.Equal((WorkflowState.Pending, token, attempts), (claim!.Status, claim.OwnerXid, claim.RecoveryAttempts));
        }
        async Task RevokeAsync()
        {
            await db.CancelWorkflowsAsync([id]);
            await pendingWithNoToken(id); // PENDING again, with no token
        }

        // Held by the start that wrote it: neither flag takes it.
        Assert.False((await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: true, isDequeuedRequest: false)).ShouldExecuteOnThisExecutor);
        Assert.False((await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: true)).ShouldExecuteOnThisExecutor);
        await AssertHeldAsync(first, 1);

        await RevokeAsync();
        var recovery = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: true, isDequeuedRequest: false);
        Assert.True(recovery.ShouldExecuteOnThisExecutor);
        Assert.NotNull(recovery.OwnerXid);
        Assert.NotEqual(first, recovery.OwnerXid);
        await AssertHeldAsync(recovery.OwnerXid, 2);
        Assert.False((await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: true)).ShouldExecuteOnThisExecutor);
        await AssertHeldAsync(recovery.OwnerXid, 2);

        await RevokeAsync();
        var dequeue = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: true);
        Assert.True(dequeue.ShouldExecuteOnThisExecutor);
        Assert.NotEqual(recovery.OwnerXid, dequeue.OwnerXid); // each admitted start holds its own token
        await AssertHeldAsync(dequeue.OwnerXid, 3);

        var plain = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        Assert.False(plain.ShouldExecuteOnThisExecutor);
        await AssertHeldAsync(dequeue.OwnerXid, 3);
    }

    // B claims a workflow and runs it, held inside its body. A stale process calls the public starts with the dequeue
    // and the recovery flag: none takes the claim over. They run no body and count no attempt; B keeps its token and
    // its executor and finishes, and the stale start's handle gets B's result.
    public static async Task APublicStartWithAFlagNeverTakesOverAClaimedRun(SystemDatabase db)
    {
        var version = Unique("v");
        var b = RecoveryRunner.Start(db, Unique("owner"), version, offset: 1);
        var stale = RecoveryRunner.Start(db, Unique("stale"), version, offset: 100);
        var (id, token) = await b.ClaimedOnQueueAsync(db, Unique("q"), 5);
        var run = await b.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None);
        Assert.NotNull(run);
        await b.Gate.Reached.Task.WaitAsync(Patience); // inside its body, its first step recorded

        var staleHandle = await stale.Executor.StartWorkflowAsync<int>(
            stale.Workflow, args: [5], options: new StartWorkflowOptions { WorkflowId = id }, isDequeuedRequest: true);
        await stale.Executor.ExecuteWorkflowByIdAsync(id, isRecoveryRequest: true, isDequeuedRequest: false);
        await stale.Executor.ExecuteWorkflowByIdAsync(id, isRecoveryRequest: false, isDequeuedRequest: true);

        var held = await db.GetWorkflowClaimAsync(id);
        Assert.Equal((WorkflowState.Pending, token, 1), (held!.Status, held.OwnerXid, held.RecoveryAttempts));
        Assert.Equal(b.Executor.ExecutorId, (await StatusAsync(db, id)).ExecutorId);

        b.Gate.Release.SetResult();
        Assert.Equal(7, Assert.IsType<int>(await run.GetResultAsync().WaitAsync(Patience)));
        Assert.Equal(7, await staleHandle.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(2, b.Steps.InvocationCount);
        Assert.Equal(0, stale.Steps.InvocationCount);
        Assert.False(stale.Gate.Reached.Task.IsCompleted);
        var done = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Success, done.Status);
        Assert.Equal(1, done.RecoveryAttempts); // the claim's only
        stale.Gate.Release.SetResult();
    }

    // The registry joins name/class/instance into one string, where "Run/Async" + "Host" and "Run" + "Async/Host" meet.
    // The claim compares each component: the other workflow's row stays ENQUEUED with its attempts and runs no body. A
    // provider that claims it all the same meets the dispatch's own comparison: no workflow, nothing written.
    public static async Task ARowWhoseJoinedNameMeetsARegisteredOneIsNotRun(SystemDatabase db)
    {
        var steps = new OffsetStepService(1);
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: Unique("exec"), appVersion: Unique("v"));
        var proxy = DbosProxyFactory.CreateProxy<ITestStepService>(steps, null, executor.CreateInvocationHandler());
        var gate = new RecoveryGate();
        gate.Release.SetResult();
        executor.RegisterWorkflow(new RegisteredWorkflow(
            WorkflowName: "Run/Async", ClassName: "Host", InstanceName: null,
            Target: new GatedWorkflowHost(proxy, gate, stepAfterGate: true),
            WorkflowMethod: typeof(GatedWorkflowHost).GetMethod(nameof(GatedWorkflowHost.RunAsync))!,
            MaxRecoveryAttempts: 3, SerializationStrategy: SerializationStrategy.Default));
        var queue = new Queue(Unique("q"));
        var inputs = DbosJsonSerializer.Instance.Serialize(new object?[] { 5 });
        var other = await EnqueuedRowAsync(db, executor, queue.Name, "Run", "Async/Host", inputs);
        var own = await EnqueuedRowAsync(db, executor, queue.Name, "Run/Async", "Host", inputs);

        var token = Guid.NewGuid().ToString();
        Assert.Equal([own], await ClaimAsync(db, executor, queue, token));
        Assert.NotNull(await executor.ExecuteClaimedWorkflowAsync(own, token, CancellationToken.None));
        Assert.Equal(7, await db.AwaitWorkflowResultAsync<int>(own, DbosJsonSerializer.Instance).WaitAsync(Patience));
        var waiting = await StatusAsync(db, other);
        Assert.Equal(WorkflowState.Enqueued, waiting.Status);
        Assert.Equal(0, waiting.RecoveryAttempts);
        Assert.Null(executor.GetRegisteredWorkflow("Run", "Async/Host"));

        var careless = Guid.NewGuid().ToString(); // a claim with no filter, as a provider that ignores it
        Assert.Equal([other], await db.GetAndStartQueuedWorkflowsAsync(
            queue, executor.ExecutorId, executor.LatestApplicationVersion, partitionKey: null, careless));
        await Assert.ThrowsAsync<DbosWorkflowFunctionNotFoundException>(
            () => executor.ExecuteClaimedWorkflowAsync(other, careless, CancellationToken.None));
        var untouched = await StatusAsync(db, other);
        Assert.Equal(WorkflowState.Pending, untouched.Status);
        Assert.Null(untouched.Error);
        Assert.Empty(await db.ListWorkflowStepsAsync(other, loadOutput: false, limit: null, offset: null));
        Assert.Equal(2, steps.InvocationCount); // the registered workflow's two steps only

        await db.CancelWorkflowsAsync([other]); // the Postgres tests share one schema
    }

    // A row recorded in a serialization this executor does not know is a gap of this executor, not a data error: the
    // claim leaves it ENQUEUED with its attempts and no error, and its sibling runs. A provider that claims it all the
    // same meets the dispatch's own check: nothing decoded, nothing written.
    public static async Task ARowInAnUnknownSerializationStaysEnqueuedAndItsSiblingRuns(SystemDatabase db)
    {
        var runner = RecoveryRunner.Start(db, Unique("exec"), Unique("v"), offset: 1);
        runner.Gate.Release.SetResult();
        var queue = new Queue(Unique("q"));
        var foreign = await runner.EnqueuedRowAsync(db, queue.Name, "gASVCAAAAAAAAABdlEsFYS4=", "py_pickle");
        var sibling = await runner.EnqueuedRowAsync(
            db, queue.Name, DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }), DbosJsonSerializer.SerializerName);

        var token = Guid.NewGuid().ToString();
        Assert.Equal([sibling], await ClaimAsync(db, runner.Executor, queue, token));
        Assert.NotNull(await runner.Executor.ExecuteClaimedWorkflowAsync(sibling, token, CancellationToken.None));
        Assert.Equal(7, await db.AwaitWorkflowResultAsync<int>(sibling, DbosJsonSerializer.Instance).WaitAsync(Patience));
        var waiting = await StatusAsync(db, foreign);
        Assert.Equal(WorkflowState.Enqueued, waiting.Status);
        Assert.Equal(0, waiting.RecoveryAttempts);
        Assert.Null(waiting.Error);

        var careless = Guid.NewGuid().ToString(); // a claim with no filter, as a provider that ignores it
        Assert.Equal([foreign], await db.GetAndStartQueuedWorkflowsAsync(
            queue, runner.Executor.ExecutorId, runner.Executor.LatestApplicationVersion, partitionKey: null, careless));
        var refused = await Assert.ThrowsAsync<DbosUnknownSerializationException>(
            () => runner.Executor.ExecuteClaimedWorkflowAsync(foreign, careless, CancellationToken.None));
        Assert.Equal("py_pickle", refused.Serialization);
        var untouched = await StatusAsync(db, foreign);
        Assert.Equal(WorkflowState.Pending, untouched.Status);
        Assert.Null(untouched.Error);
        Assert.Null(untouched.Output);
        Assert.Equal(2, runner.Steps.InvocationCount); // the sibling's two steps only

        await db.CancelWorkflowsAsync([foreign]); // the Postgres tests share one schema
    }

    // A step that returned null recorded neither an output nor an error. Its checkpoint still says it ran: the
    // recovered workflow replays it as null and does not run it again.
    public static async Task AStepThatReturnedNullIsReplayedNotRunAgain(SystemDatabase db)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var steps = new FindsNothingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: executorId, appVersion: version);
        var proxy = DbosProxyFactory.CreateProxy<INullableStepService>(steps, null, executor.CreateInvocationHandler());
        var gate = new RecoveryGate();
        var workflow = new RegisteredWorkflow(
            WorkflowName: nameof(GatedNullStepWorkflowHost.RunAsync), ClassName: nameof(GatedNullStepWorkflowHost),
            InstanceName: null, Target: new GatedNullStepWorkflowHost(proxy, gate),
            WorkflowMethod: typeof(GatedNullStepWorkflowHost).GetMethod(nameof(GatedNullStepWorkflowHost.RunAsync))!,
            MaxRecoveryAttempts: 3, SerializationStrategy: SerializationStrategy.Default);
        executor.RegisterWorkflow(workflow);

        var staleHandle = await executor.StartWorkflowAsync<string>(workflow, args: [5]);
        var id = staleHandle.WorkflowId;
        await gate.Reached.Task.WaitAsync(Patience);
        var recorded = Assert.Single(await db.ListWorkflowStepsAsync(id, loadOutput: true, limit: null, offset: null));
        Assert.Null(recorded.Output);
        Assert.Null(recorded.Error);

        Assert.Equal([id], await executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
        var token = Guid.NewGuid().ToString();
        Assert.Equal([id], await ClaimAsync(db, executor, new Queue(Constants.DbosInternalQueue), token));
        var run = await executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None);
        Assert.NotNull(run);
        gate.Release.SetResult();

        Assert.Equal("nothing", Assert.IsType<string>(await run.GetResultAsync().WaitAsync(Patience)));
        Assert.Equal(1, steps.InvocationCount);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => staleHandle.GetResultAsync().WaitAsync(Patience));
    }

    // A null recorded for an int parameter is a data error, not a 0: the claimed workflow fails with its cause, under
    // the claim's token, and runs no body.
    public static async Task AClaimedRowWithANullForAnIntParameterFailsWithItsCause(SystemDatabase db)
    {
        var runner = RecoveryRunner.Start(db, Unique("exec"), Unique("v"), offset: 1);
        runner.Gate.Release.SetResult();
        var queue = new Queue(Unique("q"));
        var id = await runner.EnqueuedRowAsync(
            db, queue.Name, DbosJsonSerializer.Instance.Serialize(new object?[] { null }), DbosJsonSerializer.SerializerName);
        var token = Guid.NewGuid().ToString();
        Assert.Equal([id], await ClaimAsync(db, runner.Executor, queue, token));

        Assert.Null(await runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None));
        var failed = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.Error, failed.Status);
        Assert.Contains(nameof(DbosWorkflowInputsException), failed.Error!.SerializedError);
        Assert.Contains("Int32", failed.Error.SerializedError); // the cause, kept
        Assert.Equal(0, runner.Steps.InvocationCount);
        Assert.False(runner.Gate.Reached.Task.IsCompleted);
    }

    // The largest MaxRecoveryAttempts, 2,147,483,645 (RecoveryAttemptCount.MaxSettableLimit; a larger one is refused
    // at registration), lets a workflow run up to its last attempt, 2,147,483,646, with nothing overflowing on the way:
    // on a claimed start and on a recovery start alike.
    // #125 (E127-2): a resume returns a cancelled workflow to a queue and changes nothing else on its row (Java and
    // Python also clear its attempts, deadline and deduplication ID). The claim then reads the row as it was: an expired
    // deadline cancels the workflow again before its body; a recovery count at the limit dead-letters it; a row with a
    // timeout and no deadline gets the claim's time plus the timeout, and runs.
    public static async Task AResumedWorkflowsClaimReadsItsDeadlineAndAttemptsAsTheyWere(
        SystemDatabase db, Func<string, long?, Task> setStoredAttempts)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1, maxRecoveryAttempts: 3);
        runner.Gate.Release.SetResult();
        var internalQueue = new Queue(Constants.DbosInternalQueue);
        async Task<string> CancelledAsync(TimeSpan? timeout, DateTimeOffset? deadline)
        {
            var id = Guid.NewGuid().ToString();
            await db.InitWorkflowStatusAsync(
                DirectStart(id, executorId, version) with { Timeout = timeout, Deadline = deadline },
                maxRetries: 3, isRecoveryRequest: false, isDequeuedRequest: false);
            await db.CancelWorkflowsAsync([id]);
            return id;
        }
        async Task<string> ResumedAndClaimedAsync(string id)
        {
            await db.ResumeWorkflowsAsync([id], queueName: null);
            var token = Guid.NewGuid().ToString();
            Assert.Equal([id], await ClaimAsync(db, runner.Executor, internalQueue, token));
            return token;
        }

        var expiredAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 60_000);
        var expired = await CancelledAsync(TimeSpan.FromMinutes(1), expiredAt);
        var expiredToken = await ResumedAndClaimedAsync(expired);
        await runner.Executor.ExecuteClaimedWorkflowAsync(expired, expiredToken, CancellationToken.None);
        var cancelledAgain = await StatusAsync(db, expired);
        Assert.Equal((WorkflowState.Cancelled, expiredAt), (cancelledAgain.Status, cancelledAgain.Deadline));
        Assert.Equal(0, runner.Steps.InvocationCount); // its body never began

        var exhausted = await CancelledAsync(timeout: null, deadline: null);
        await setStoredAttempts(exhausted, 4); // the first run and 3 recoveries: the claim counts a fifth attempt
        var exhaustedToken = await ResumedAndClaimedAsync(exhausted);
        await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(
            () => runner.Executor.ExecuteClaimedWorkflowAsync(exhausted, exhaustedToken, CancellationToken.None));
        Assert.Equal(WorkflowState.MaxRecoveryAttemptsExceeded, (await StatusAsync(db, exhausted)).Status);
        Assert.Equal(0, runner.Steps.InvocationCount);

        var tenMinutes = TimeSpan.FromMinutes(10);
        var timedOnly = await CancelledAsync(tenMinutes, deadline: null);
        await db.ResumeWorkflowsAsync([timedOnly], queueName: null);
        Assert.Null((await StatusAsync(db, timedOnly)).Deadline); // the resume sets none
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var timedToken = Guid.NewGuid().ToString();
        Assert.Equal([timedOnly], await ClaimAsync(db, runner.Executor, internalQueue, timedToken));
        var after = DateTimeOffset.UtcNow;
        Assert.InRange((await StatusAsync(db, timedOnly)).Deadline!.Value, before + tenMinutes, after + tenMinutes);
        var run = await runner.Executor.ExecuteClaimedWorkflowAsync(timedOnly, timedToken, CancellationToken.None);
        Assert.Equal(7, Assert.IsType<int>(await run!.GetResultAsync().WaitAsync(Patience)));
    }

    public static async Task TheLargestMaxRecoveryAttemptsRunsAWorkflowUpToItsLastAttempt(
        SystemDatabase db, Func<string, long?, Task> setStoredAttempts, Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(
            db, executorId, version, offset: 1, maxRecoveryAttempts: RecoveryAttemptCount.MaxSettableLimit);
        runner.Gate.Release.SetResult();
        var queue = new Queue(Unique("q"));
        var claimed = await runner.EnqueuedRowAsync(
            db, queue.Name, DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }), DbosJsonSerializer.SerializerName);
        await setStoredAttempts(claimed, RecoveryAttemptCount.MaxSettableLimit); // the claim counts the last attempt
        var token = Guid.NewGuid().ToString();
        Assert.Equal([claimed], await ClaimAsync(db, runner.Executor, queue, token));
        var run = await runner.Executor.ExecuteClaimedWorkflowAsync(claimed, token, CancellationToken.None);
        Assert.NotNull(run);
        Assert.Equal(7, Assert.IsType<int>(await run.GetResultAsync().WaitAsync(Patience)));
        var done = await StatusAsync(db, claimed);
        Assert.Equal((WorkflowState.Success, RecoveryAttemptCount.MaxSettableLimit + 1), (done.Status, done.RecoveryAttempts));

        var (resumed, _) = await SeedOwnedAsync(db, executorId, version);
        await db.CancelWorkflowsAsync([resumed]);
        await pendingWithNoToken(resumed); // PENDING with no token: a recovery start takes it
        await setStoredAttempts(resumed, RecoveryAttemptCount.MaxSettableLimit);
        var start = await db.InitWorkflowStatusAsync(
            DirectStart(resumed, executorId, version), maxRetries: RecoveryAttemptCount.MaxSettableLimit,
            isRecoveryRequest: true, isDequeuedRequest: false);
        Assert.True(start.ShouldExecuteOnThisExecutor);
        var taken = await StatusAsync(db, resumed);
        Assert.Equal((WorkflowState.Pending, RecoveryAttemptCount.MaxSettableLimit + 1), (taken.Status, taken.RecoveryAttempts));

        await db.CancelWorkflowsAsync([resumed]); // the Postgres tests share one schema
    }

    // The largest MaxRecoveryAttempts is first exhausted at int.MaxValue attempts. A workflow claimed there, returned to
    // its queue without a dispatch and claimed again stays at int.MaxValue: every count saturates there, so the status
    // and the claim always read it back. Its dispatch dead-letters it with its limit. A count stored past int.MaxValue
    // (by another runtime, say) reads back as int.MaxValue and dead-letters as cleanly, on a claim and on a flagged
    // public start.
    public static async Task AttemptsSaturateAtIntMaxValueAndDeadLetterCleanly(
        SystemDatabase db, Func<string, long?, Task> setStoredAttempts, Func<string, Task<long?>> storedAttempts,
        Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(
            db, executorId, version, offset: 1, maxRecoveryAttempts: RecoveryAttemptCount.MaxSettableLimit);
        runner.Gate.Release.SetResult();
        var queue = new Queue(Unique("q"));
        var inputs = DbosJsonSerializer.Instance.Serialize(new object?[] { 5 });
        async Task<string> ClaimedAsync(string id)
        {
            var token = Guid.NewGuid().ToString();
            Assert.Equal([id], await ClaimAsync(db, runner.Executor, queue, token));
            return token;
        }
        async Task AssertDeadLetteredAsync(string id, Func<Task> dispatch)
        {
            var refused = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(dispatch);
            Assert.Equal((RecoveryAttemptCount.MaxSettableLimit, true), (refused.MaxRetries, refused.IsMaxRetriesKnown));
            var dead = await StatusAsync(db, id);
            Assert.Equal((WorkflowState.MaxRecoveryAttemptsExceeded, int.MaxValue), (dead.Status, dead.RecoveryAttempts));
            Assert.Equal(int.MaxValue, await storedAttempts(id));
        }

        var atBound = await runner.EnqueuedRowAsync(db, queue.Name, inputs, DbosJsonSerializer.SerializerName);
        await setStoredAttempts(atBound, int.MaxValue - 1L);
        await ClaimedAsync(atBound);
        Assert.Equal(int.MaxValue, await storedAttempts(atBound));
        Assert.Equal([atBound], await runner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
        Assert.Equal(WorkflowState.Enqueued, (await StatusAsync(db, atBound)).Status); // not dispatched
        var reclaimed = await ClaimedAsync(atBound);
        Assert.Equal(int.MaxValue, await storedAttempts(atBound)); // saturated, not 2,147,483,648
        Assert.Equal(int.MaxValue, (await db.GetWorkflowClaimAsync(atBound))!.RecoveryAttempts);
        await AssertDeadLetteredAsync(
            atBound, () => runner.Executor.ExecuteClaimedWorkflowAsync(atBound, reclaimed, CancellationToken.None));

        var beyond = await runner.EnqueuedRowAsync(db, queue.Name, inputs, DbosJsonSerializer.SerializerName);
        await setStoredAttempts(beyond, int.MaxValue + 5L);
        Assert.Equal(int.MaxValue, (await StatusAsync(db, beyond)).RecoveryAttempts);
        Assert.Equal(int.MaxValue, (await db.GetWorkflowClaimAsync(beyond))!.RecoveryAttempts);
        var beyondToken = await ClaimedAsync(beyond);
        await AssertDeadLetteredAsync(
            beyond, () => runner.Executor.ExecuteClaimedWorkflowAsync(beyond, beyondToken, CancellationToken.None));

        var (resumed, _) = await SeedOwnedAsync(db, executorId, version);
        await db.CancelWorkflowsAsync([resumed]);
        await pendingWithNoToken(resumed); // PENDING with no token: a flagged start takes it
        await setStoredAttempts(resumed, int.MaxValue + 5L);
        await AssertDeadLetteredAsync(resumed, () => runner.Executor.StartWorkflowAsync<int>(
            runner.Workflow, args: [5], options: new StartWorkflowOptions { WorkflowId = resumed }, isDequeuedRequest: true));

        Assert.Equal(0, runner.Steps.InvocationCount);
    }

    // recovery_attempts is nullable in both schemas, and Postgres keeps a BIGINT. Every write that counts an attempt
    // reads a NULL as 0, so such a row advances to 1 and runs, and leaves a 64-bit maximum at int.MaxValue without
    // adding to it, so such a row dead-letters cleanly. Neither fails the poll: a sibling claimed beside them runs. The
    // queue's claim and a recovery start (the init) are checked alike.
    public static async Task ANullOrA64BitAttemptCountIsCountedWithoutFailingThePoll(
        SystemDatabase db, Func<string, long?, Task> setStoredAttempts, Func<string, Task<long?>> storedAttempts,
        Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1, maxRecoveryAttempts: 3);
        runner.Gate.Release.SetResult();
        var queue = new Queue(Unique("q"));
        var inputs = DbosJsonSerializer.Instance.Serialize(new object?[] { 5 });
        async Task AssertRanOnceAsync(string id, Func<Task<int>> result)
        {
            Assert.Equal(7, await result().WaitAsync(Patience));
            var done = await StatusAsync(db, id);
            Assert.Equal((WorkflowState.Success, 1), (done.Status, done.RecoveryAttempts));
            Assert.Equal(1, await storedAttempts(id));
        }
        async Task AssertDeadLetteredAsync(string id, Func<Task> start)
        {
            var refused = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(start);
            Assert.Equal((3, true), (refused.MaxRetries, refused.IsMaxRetriesKnown));
            var dead = await StatusAsync(db, id);
            Assert.Equal((WorkflowState.MaxRecoveryAttemptsExceeded, int.MaxValue), (dead.Status, dead.RecoveryAttempts));
            Assert.Equal(int.MaxValue, await storedAttempts(id));
        }

        var counted = await runner.EnqueuedRowAsync(db, queue.Name, inputs, DbosJsonSerializer.SerializerName);
        var huge = await runner.EnqueuedRowAsync(db, queue.Name, inputs, DbosJsonSerializer.SerializerName);
        var sibling = await runner.EnqueuedRowAsync(db, queue.Name, inputs, DbosJsonSerializer.SerializerName);
        await setStoredAttempts(counted, null);
        await setStoredAttempts(huge, long.MaxValue);
        var token = Guid.NewGuid().ToString();
        Assert.Equal(new[] { counted, huge, sibling }.Order(), (await ClaimAsync(db, runner.Executor, queue, token)).Order());
        foreach (var id in new[] { counted, sibling })
        {
            var run = await runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None);
            Assert.NotNull(run);
            await AssertRanOnceAsync(id, async () => Assert.IsType<int>(await run.GetResultAsync()));
        }
        await AssertDeadLetteredAsync(huge, () => runner.Executor.ExecuteClaimedWorkflowAsync(huge, token, CancellationToken.None));

        async Task<string> ResumedAsync(long? attempts) // PENDING with no token: a flagged start takes it
        {
            var (id, _) = await SeedOwnedAsync(db, executorId, version);
            await db.CancelWorkflowsAsync([id]);
            await pendingWithNoToken(id);
            await setStoredAttempts(id, attempts);
            return id;
        }
        Task<WorkflowHandle<int>> FlaggedStartAsync(string id) => runner.Executor.StartWorkflowAsync<int>(
            runner.Workflow, args: [5], options: new StartWorkflowOptions { WorkflowId = id }, isDequeuedRequest: true);
        var resumedNull = await ResumedAsync(null);
        var started = await FlaggedStartAsync(resumedNull);
        await AssertRanOnceAsync(resumedNull, () => started.GetResultAsync());
        var resumedHuge = await ResumedAsync(long.MaxValue);
        await AssertDeadLetteredAsync(resumedHuge, () => FlaggedStartAsync(resumedHuge));

        Assert.Equal(6, runner.Steps.InvocationCount); // two steps for each of the three runs
    }

    // Only the write that dead-letters a workflow knows its limit: the row does not store it. A later start that finds
    // the workflow dead-lettered, a plain one or a stale recovery or dequeue start, reports the limit as unknown,
    // whatever limit it was given, and changes nothing.
    public static async Task ALaterStartOfADeadLetteredWorkflowReportsItsLimitAsUnknown(SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var (id, _) = await SeedOwnedAsync(db, executorId, version);
        await db.CancelWorkflowsAsync([id]);
        await pendingWithNoToken(id); // PENDING with no token, one attempt
        var marked = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(() => db.InitWorkflowStatusAsync(
            DirectStart(id, executorId, version), maxRetries: 0, isRecoveryRequest: true, isDequeuedRequest: false));
        Assert.Equal((0, true), (marked.MaxRetries, marked.IsMaxRetriesKnown));
        var dead = await StatusAsync(db, id);
        Assert.Equal(WorkflowState.MaxRecoveryAttemptsExceeded, dead.Status);

        foreach (var (recovery, dequeue) in new[] { (false, false), (true, false), (false, true) })
        {
            var later = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(() => db.InitWorkflowStatusAsync(
                DirectStart(id, Unique("later"), version), maxRetries: 100, isRecoveryRequest: recovery, isDequeuedRequest: dequeue));
            Assert.Equal(
                (id, DbosMaxRecoveryAttemptsExceededException.UnknownMaxRetries, false),
                (later.WorkflowId, later.MaxRetries, later.IsMaxRetriesKnown));
            var row = await StatusAsync(db, id);
            Assert.Equal(
                (WorkflowState.MaxRecoveryAttemptsExceeded, dead.RecoveryAttempts, dead.ExecutorId),
                (row.Status, row.RecoveryAttempts, row.ExecutorId));
        }
    }

    // A caller that waits for a dead-lettered workflow is told so: the wait ends with
    // DbosMaxRecoveryAttemptsExceededException instead of polling forever. Only the dispatch that dead-letters it knows
    // its limit: the row does not store it, and its attempts do not give it back. At limit 1, claim #3 is taken back
    // by a recovery before its start check, and claim #4 dead-letters the workflow at four attempts, not three, so the
    // wait reports the limit as unknown.
    public static async Task AWaitForADeadLetteredWorkflowEnds(SystemDatabase db)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        var runner = RecoveryRunner.Start(db, executorId, version, offset: 1, maxRecoveryAttempts: 1); // cutoff: 2
        var queue = new Queue(Unique("q"));
        var handle = await runner.Executor.StartWorkflowAsync<int>(
            runner.Workflow, args: [5], options: new StartWorkflowOptions { QueueName = queue.Name });
        var id = handle.WorkflowId;
        var token = "";
        for (var claim = 1; claim <= 4; claim++) // each claim counts an attempt; a recovery returns it to the queue
        {
            if (claim > 1)
                Assert.Equal([id], await runner.Executor.RecoverPendingWorkflowsAsync([executorId], version, CancellationToken.None));
            token = Guid.NewGuid().ToString();
            Assert.Equal([id], await ClaimAsync(db, runner.Executor, queue, token));
        }
        var dispatched = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(
            () => runner.Executor.ExecuteClaimedWorkflowAsync(id, token, CancellationToken.None));
        Assert.Equal((1, true), (dispatched.MaxRetries, dispatched.IsMaxRetriesKnown));
        var dead = await StatusAsync(db, id);
        Assert.Equal((WorkflowState.MaxRecoveryAttemptsExceeded, 4), (dead.Status, dead.RecoveryAttempts));

        var waited = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(
            () => handle.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(id, waited.WorkflowId);
        Assert.False(waited.IsMaxRetriesKnown);
        Assert.Equal(DbosMaxRecoveryAttemptsExceededException.UnknownMaxRetries, waited.MaxRetries);
        Assert.DoesNotContain("maximum of", waited.Message);
        Assert.Equal(0, runner.Steps.InvocationCount);
    }

    // A resumed workflow (PENDING, no owner token) recorded in a codec only some executors read. A flagged public start
    // that would not run it writes nothing: one that cannot read its codec is refused, and one given a queue runs no
    // body here. Neither leaves a token, an attempt or its executor ID on the row, so an executor that reads the codec
    // takes it with a flagged start, with no restart, and runs it once.
    public static async Task AFlaggedStartThatWouldNotRunARowWritesNothing(SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var version = Unique("v");
        var codec = new RenamedJsonSerializer("custom_codec");
        var reader = RecoveryRunner.Start(db, Unique("reader"), version, offset: 1, serializer: codec);
        var other = RecoveryRunner.Start(db, Unique("other"), version, offset: 100);
        reader.Gate.Release.SetResult();
        other.Gate.Release.SetResult();
        var writer = Unique("gone");
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            DirectStart(id, writer, version) with { Serialization = codec.Name },
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.CancelWorkflowsAsync([id]);
        await pendingWithNoToken(id); // PENDING with no token
        async Task AssertUntouchedAsync()
        {
            var claim = await db.GetWorkflowClaimAsync(id);
            Assert.Equal((WorkflowState.Pending, (string?)null, 1), (claim!.Status, claim.OwnerXid, claim.RecoveryAttempts));
            Assert.Equal(writer, (await StatusAsync(db, id)).ExecutorId);
        }
        var options = new StartWorkflowOptions { WorkflowId = id };

        var refused = await Assert.ThrowsAsync<DbosUnknownSerializationException>(
            () => other.Executor.StartWorkflowAsync<int>(other.Workflow, args: [5], options: options, isDequeuedRequest: true));
        Assert.Equal((id, codec.Name), (refused.WorkflowId, refused.Serialization));
        await AssertUntouchedAsync();
        await Assert.ThrowsAsync<DbosUnknownSerializationException>(
            () => other.Executor.ExecuteWorkflowByIdAsync(id, isRecoveryRequest: true, isDequeuedRequest: false));
        await AssertUntouchedAsync();

        var queued = await reader.Executor.StartWorkflowAsync<int>(
            reader.Workflow, args: [5], options: options with { QueueName = Unique("q") }, isDequeuedRequest: true);
        await AssertUntouchedAsync();

        var run = await reader.Executor.StartWorkflowAsync<int>(
            reader.Workflow, args: [5], options: options, isDequeuedRequest: true);
        Assert.Equal(7, await run.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(7, await queued.GetResultAsync().WaitAsync(Patience));
        Assert.Equal(2, reader.Steps.InvocationCount); // one run
        Assert.Equal(0, other.Steps.InvocationCount);
        var done = await StatusAsync(db, id);
        Assert.Equal(
            (WorkflowState.Success, 2, reader.Executor.ExecutorId, codec.Name),
            (done.Status, done.RecoveryAttempts, done.ExecutorId, (await db.GetWorkflowClaimAsync(id))!.Serialization));
    }

    // A stale process's flagged start of a workflow that another execution holds, or that has ended, leaves the row
    // exactly as it was: its status, attempts and executor, before and after it succeeds, fails or is cancelled. Not
    // even past the cutoff (maxRetries 0) does it report a dead-letter that did not happen.
    public static async Task AStaleFlaggedStartLeavesAnotherExecutionsRowAsItWas(SystemDatabase db)
    {
        var version = Unique("v");
        var ownerId = Unique("owner");
        var staleId = Unique("stale");
        foreach (var end in new[] { WorkflowState.Success, WorkflowState.Error, WorkflowState.Cancelled })
        {
            var (id, token) = await SeedOwnedAsync(db, ownerId, version);
            async Task AssertStaleStartsChangeNothingAsync(WorkflowState state)
            {
                foreach (var maxRetries in new[] { 100, 0 })
                {
                    foreach (var (recovery, dequeue) in new[] { (true, false), (false, true) })
                    {
                        var start = await db.InitWorkflowStatusAsync(
                            DirectStart(id, staleId, version), maxRetries, isRecoveryRequest: recovery, isDequeuedRequest: dequeue);
                        Assert.Equal((state, false), (start.Status, start.ShouldExecuteOnThisExecutor));
                        var row = await StatusAsync(db, id);
                        Assert.Equal((state, 1, ownerId), (row.Status, row.RecoveryAttempts, row.ExecutorId));
                    }
                }
            }

            await AssertStaleStartsChangeNothingAsync(WorkflowState.Pending);
            switch (end)
            {
                case WorkflowState.Success:
                    await db.RecordWorkflowOutputAsync(id, DbosJsonSerializer.Instance.Serialize(7), token);
                    break;
                case WorkflowState.Error:
                    await db.RecordWorkflowErrorAsync(
                        id, DbosJsonSerializer.Instance.SerializeException(new InvalidOperationException("failed")), token);
                    break;
                default:
                    await db.CancelWorkflowsAsync([id]);
                    break;
            }
            Assert.Equal(end, (await StatusAsync(db, id)).Status);
            await AssertStaleStartsChangeNothingAsync(end);
        }
    }

    // A workflow that finished in a serialization the caller does not know: its output or error is not decoded with the
    // caller's serializer in place of the row's. The wait ends with the unknown-serialization error, with no decode.
    public static async Task AResultInAnUnknownSerializationIsNotDecodedWithTheCallersSerializer(SystemDatabase db)
    {
        var executorId = Unique("exec");
        var version = Unique("v");
        async Task<string> FinishedAsync(bool failed)
        {
            var id = Guid.NewGuid().ToString();
            var start = await db.InitWorkflowStatusAsync(
                DirectStart(id, executorId, version) with { Serialization = "py_pickle" },
                maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            if (failed)
                await db.RecordWorkflowErrorAsync(id, "gASVBQAAAAAAAACMAWWULg==", start.OwnerXid);
            else
                await db.RecordWorkflowOutputAsync(id, "gASVBQAAAAAAAABLBy4=", start.OwnerXid);
            return id;
        }
        var caller = new DecodeCountingSerializer();

        foreach (var id in new[] { await FinishedAsync(failed: false), await FinishedAsync(failed: true) })
        {
            var refused = await Assert.ThrowsAsync<DbosUnknownSerializationException>(
                () => db.AwaitWorkflowResultAsync<int>(id, caller).WaitAsync(Patience));
            Assert.Equal((id, "py_pickle"), (refused.WorkflowId, refused.Serialization));
        }
        Assert.Equal(0, caller.Decodes);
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

    private Task PendingWithNoTokenAsync(string workflowId) =>
        PendingWithNoToken.OnPostgresAsync(_fixture.ConnectionString, Schema, workflowId);

    // Writes and reads the stored attempt count as it is (NULL included), past what the DAOs read back.
    private async Task SetStoredAttemptsAsync(string workflowId, long? attempts)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE \"{Schema}\".workflow_status SET recovery_attempts = @attempts WHERE workflow_uuid = @id", conn);
        cmd.Parameters.Add(new NpgsqlParameter("attempts", NpgsqlTypes.NpgsqlDbType.Bigint) { Value = (object?)attempts ?? DBNull.Value });
        cmd.Parameters.AddWithValue("id", workflowId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private async Task<long?> StoredAttemptsAsync(string workflowId)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"SELECT recovery_attempts FROM \"{Schema}\".workflow_status WHERE workflow_uuid = @id", conn);
        cmd.Parameters.AddWithValue("id", workflowId);
        return await cmd.ExecuteScalarAsync() is long stored ? stored : null;
    }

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
    public async Task ARecoveryOrADequeueStartTakesOnlyAPendingRowWithNoToken()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARecoveryOrADequeueStartTakesOnlyAPendingRowWithNoToken(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task APublicStartWithAFlagNeverTakesOverAClaimedRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.APublicStartWithAFlagNeverTakesOverAClaimedRun(db);
    }

    [Fact]
    public async Task ARowWhoseJoinedNameMeetsARegisteredOneIsNotRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARowWhoseJoinedNameMeetsARegisteredOneIsNotRun(db);
    }

    [Fact]
    public async Task ARowInAnUnknownSerializationStaysEnqueuedAndItsSiblingRuns()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARowInAnUnknownSerializationStaysEnqueuedAndItsSiblingRuns(db);
    }

    [Fact]
    public async Task AStepThatReturnedNullIsReplayedNotRunAgain()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStepThatReturnedNullIsReplayedNotRunAgain(db);
    }

    [Fact]
    public async Task TheLargestMaxRecoveryAttemptsRunsAWorkflowUpToItsLastAttempt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.TheLargestMaxRecoveryAttemptsRunsAWorkflowUpToItsLastAttempt(db, SetStoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AResumedWorkflowsClaimReadsItsDeadlineAndAttemptsAsTheyWere()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AResumedWorkflowsClaimReadsItsDeadlineAndAttemptsAsTheyWere(db, SetStoredAttemptsAsync);
    }

    [Fact]
    public async Task AttemptsSaturateAtIntMaxValueAndDeadLetterCleanly()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AttemptsSaturateAtIntMaxValueAndDeadLetterCleanly(db, SetStoredAttemptsAsync, StoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task ANullOrA64BitAttemptCountIsCountedWithoutFailingThePoll()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ANullOrA64BitAttemptCountIsCountedWithoutFailingThePoll(db, SetStoredAttemptsAsync, StoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task ALaterStartOfADeadLetteredWorkflowReportsItsLimitAsUnknown()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ALaterStartOfADeadLetteredWorkflowReportsItsLimitAsUnknown(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AWaitForADeadLetteredWorkflowEnds()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AWaitForADeadLetteredWorkflowEnds(db);
    }

    [Fact]
    public async Task AFlaggedStartThatWouldNotRunARowWritesNothing()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AFlaggedStartThatWouldNotRunARowWritesNothing(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AStaleFlaggedStartLeavesAnotherExecutionsRowAsItWas()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleFlaggedStartLeavesAnotherExecutionsRowAsItWas(db);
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

    [Fact]
    public async Task AClaimPausedPastARecoveryAndANewClaimStartsNothing()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimPausedPastARecoveryAndANewClaimStartsNothing(db);
    }

    [Fact]
    public async Task ACancelledLiveBodyRecordsNothingMore()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ACancelledLiveBodyRecordsNothingMore(db);
    }

    [Fact]
    public async Task FencedWritesNeedThePendingRowAndItsToken()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.FencedWritesNeedThePendingRowAndItsToken(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AClaimedWorkflowWhoseInputsDoNotDecodeFailsWithItsCause()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimedWorkflowWhoseInputsDoNotDecodeFailsWithItsCause(db);
    }

    [Fact]
    public async Task AVersionlessExecutorLeavesARowItCannotRunEnqueued()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AVersionlessExecutorLeavesARowItCannotRunEnqueued(db);
    }

    [Fact]
    public async Task APortableRowKeepsItsSerializationWhenACsharpStjExecutorRunsIt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.APortableRowKeepsItsSerializationWhenACsharpStjExecutorRunsIt(db);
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

    private Task PendingWithNoTokenAsync(string workflowId) => PendingWithNoToken.OnSqliteAsync(_fixture.ConnectionString, workflowId);

    // Writes and reads the stored attempt count as it is (NULL included), past what the DAOs read back.
    private async Task SetStoredAttemptsAsync(string workflowId, long? attempts)
    {
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE workflow_status SET recovery_attempts = @attempts WHERE workflow_uuid = @id";
        cmd.Parameters.AddWithValue("@attempts", (object?)attempts ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", workflowId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private async Task<long?> StoredAttemptsAsync(string workflowId)
    {
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT recovery_attempts FROM workflow_status WHERE workflow_uuid = @id";
        cmd.Parameters.AddWithValue("@id", workflowId);
        return await cmd.ExecuteScalarAsync() is long stored ? stored : null;
    }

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
    public async Task ARecoveryOrADequeueStartTakesOnlyAPendingRowWithNoToken()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARecoveryOrADequeueStartTakesOnlyAPendingRowWithNoToken(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task APublicStartWithAFlagNeverTakesOverAClaimedRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.APublicStartWithAFlagNeverTakesOverAClaimedRun(db);
    }

    [Fact]
    public async Task ARowWhoseJoinedNameMeetsARegisteredOneIsNotRun()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARowWhoseJoinedNameMeetsARegisteredOneIsNotRun(db);
    }

    [Fact]
    public async Task ARowInAnUnknownSerializationStaysEnqueuedAndItsSiblingRuns()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ARowInAnUnknownSerializationStaysEnqueuedAndItsSiblingRuns(db);
    }

    [Fact]
    public async Task AStepThatReturnedNullIsReplayedNotRunAgain()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStepThatReturnedNullIsReplayedNotRunAgain(db);
    }

    [Fact]
    public async Task TheLargestMaxRecoveryAttemptsRunsAWorkflowUpToItsLastAttempt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.TheLargestMaxRecoveryAttemptsRunsAWorkflowUpToItsLastAttempt(db, SetStoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AResumedWorkflowsClaimReadsItsDeadlineAndAttemptsAsTheyWere()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AResumedWorkflowsClaimReadsItsDeadlineAndAttemptsAsTheyWere(db, SetStoredAttemptsAsync);
    }

    [Fact]
    public async Task AttemptsSaturateAtIntMaxValueAndDeadLetterCleanly()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AttemptsSaturateAtIntMaxValueAndDeadLetterCleanly(db, SetStoredAttemptsAsync, StoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task ANullOrA64BitAttemptCountIsCountedWithoutFailingThePoll()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ANullOrA64BitAttemptCountIsCountedWithoutFailingThePoll(db, SetStoredAttemptsAsync, StoredAttemptsAsync, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task ALaterStartOfADeadLetteredWorkflowReportsItsLimitAsUnknown()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ALaterStartOfADeadLetteredWorkflowReportsItsLimitAsUnknown(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AWaitForADeadLetteredWorkflowEnds()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AWaitForADeadLetteredWorkflowEnds(db);
    }

    [Fact]
    public async Task AFlaggedStartThatWouldNotRunARowWritesNothing()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AFlaggedStartThatWouldNotRunARowWritesNothing(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AStaleFlaggedStartLeavesAnotherExecutionsRowAsItWas()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AStaleFlaggedStartLeavesAnotherExecutionsRowAsItWas(db);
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

    [Fact]
    public async Task AClaimPausedPastARecoveryAndANewClaimStartsNothing()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimPausedPastARecoveryAndANewClaimStartsNothing(db);
    }

    [Fact]
    public async Task ACancelledLiveBodyRecordsNothingMore()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.ACancelledLiveBodyRecordsNothingMore(db);
    }

    [Fact]
    public async Task FencedWritesNeedThePendingRowAndItsToken()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.FencedWritesNeedThePendingRowAndItsToken(db, PendingWithNoTokenAsync);
    }

    [Fact]
    public async Task AClaimedWorkflowWhoseInputsDoNotDecodeFailsWithItsCause()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimedWorkflowWhoseInputsDoNotDecodeFailsWithItsCause(db);
    }

    [Fact]
    public async Task AVersionlessExecutorLeavesARowItCannotRunEnqueued()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AVersionlessExecutorLeavesARowItCannotRunEnqueued(db);
    }

    [Fact]
    public async Task APortableRowKeepsItsSerializationWhenACsharpStjExecutorRunsIt()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.APortableRowKeepsItsSerializationWhenACsharpStjExecutorRunsIt(db);
    }

    // SQLite only, as ruled: the coercion is dialect-free; its unit tests are in ArgumentCoercionTests.
    [Fact]
    public async Task AClaimedRowWithANullForAnIntParameterFailsWithItsCause()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AClaimedRowWithANullForAnIntParameterFailsWithItsCause(db);
    }

    // SQLite only, as ruled: the reader is chosen in SystemDatabase, above the dialect.
    [Fact]
    public async Task AResultInAnUnknownSerializationIsNotDecodedWithTheCallersSerializer()
    {
        await using var db = OpenDb();
        await DbosExecutorTests.AResultInAnUnknownSerializationIsNotDecodedWithTheCallersSerializer(db);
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

    // The by-ID start keeps its signature too, and no public member takes a claim's owner token: the start under a
    // token stays internal, for the queue service.
    [Fact]
    public void ExecuteWorkflowByIdAsyncKeepsItsSignatureAndNoPublicMemberTakesAClaimToken()
    {
        var method = Assert.Single(
            typeof(DbosExecutor).GetMethods(BindingFlags.Public | BindingFlags.Instance),
            m => m.Name == nameof(DbosExecutor.ExecuteWorkflowByIdAsync));
        Assert.Equal(
            new[]
            {
                (typeof(string), "workflowId"),
                (typeof(bool), "isRecoveryRequest"),
                (typeof(bool), "isDequeuedRequest"),
                (typeof(CancellationToken), "ct"),
            },
            method.GetParameters().Select(p => (p.ParameterType, p.Name!)));

        var publicParameters = typeof(DbosExecutor)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetParameters());
        Assert.DoesNotContain(publicParameters, p => p.Name is "claimToken" or "ownerXid");
    }
}
