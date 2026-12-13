using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Dbos.Transact.Context;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using Microsoft.Data.Sqlite;
using Npgsql;
using WorkflowTimeout = Dbos.Transact.Workflow.Timeout;

namespace Dbos.Transact.Tests.Execution;

// Child workflows, part 1: a workflow started from a workflow body is recorded in its parent (issue #107). The start
// path lives in DbosExecutor; its tests are here, apart from DbosExecutorTests, because most of them run a simulated
// restart on both dialects: a DBOS instance is disposed while its parent's body is held, and a new one is launched
// under the same executor ID, so the parent is recovered and replayed. (A real process kill is not simulated here.)

// ── Test workflow types ───────────────────────────────────────────────────────

#pragma warning disable CA1812 // proxied/instantiated via reflection
file static class ChildNames
{
    public const string Child = "child";
    public const string OtherChild = "other-child";
    public const string ContextChild = "context-child";
    public const string Parent = "parent";

    // Fixed class names, so the rows that a 0.2.4 executor wrote (Fixtures/ChildWorkflows) name these registrations.
    public const string ChildClass = "child-test-children";
    public const string ParentClass = "child-test-parent";

    // A class that also has a workflow named "child", and a second instance of ChildClass.
    public const string OtherClass = "child-test-other-class";
    public const string SecondInstance = "second";
}

// How often each workflow body was entered, by workflow ID, across all the DBOS instances of one test; and, while Hold
// is set, every child body waits for it after it entered.
file sealed class ChildCounters
{
    private readonly ConcurrentDictionary<string, int> _entries = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _entered = new();

    public TaskCompletionSource? Hold { get; set; }

    public async Task EnterAsync(string workflowId)
    {
        _entries.AddOrUpdate(workflowId, 1, (_, n) => n + 1);
        EnteredSignal(workflowId).TrySetResult();
        if (Hold is { } hold)
            await hold.Task;
    }

    public int Entries(string workflowId) => _entries.TryGetValue(workflowId, out var n) ? n : 0;

    public int Total => _entries.Values.Sum();

    public Task Entered(string workflowId) => EnteredSignal(workflowId).Task;

    private TaskCompletionSource EnteredSignal(string workflowId) =>
        _entered.GetOrAdd(workflowId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
}

file interface IChildHost
{
    Task<int> ChildAsync(int n);

    Task<int> OtherChildAsync(int n);

    Task<string> ContextChildAsync(int n);
}

[WorkflowClassName(ChildNames.ChildClass)]
file sealed class ChildHost(ChildCounters counters) : IChildHost
{
    // Ten times its input; a negative input fails the child. Asynchronous, so its failure is the task's: a body that
    // throws before it returns a task reaches its caller wrapped in a TargetInvocationException (as on main).
    [Workflow(Name = ChildNames.Child)]
    public async Task<int> ChildAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        if (n < 0)
            throw new InvalidOperationException($"the child refuses {n}");
        return n * 10;
    }

    [Workflow(Name = ChildNames.OtherChild)]
    public async Task<int> OtherChildAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return n;
    }

    // What its body's context says: Parent, Timeout and Deadline (public), then DeadlineEpochMs (the stored deadline
    // that its own children inherit); "-" for none.
    [Workflow(Name = ChildNames.ContextChild)]
    public async Task<string> ContextChildAsync(int n)
    {
        var context = DbosContextHolder.Get()!;
        var seen = string.Join('|',
            context.Parent?.WorkflowId ?? "-",
            context.Timeout?.TotalMilliseconds.ToString(CultureInfo.InvariantCulture) ?? "-",
            context.Deadline?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) ?? "-",
            context.DeadlineEpochMs?.ToString(CultureInfo.InvariantCulture) ?? "-");
        await counters.EnterAsync(context.WorkflowId!);
        return seen;
    }
}

file interface IOtherClassChildHost
{
    Task<int> ChildAsync(int n);
}

// The same workflow name as ChildHost's child, in another class.
[WorkflowClassName(ChildNames.OtherClass)]
file sealed class OtherClassChildHost(ChildCounters counters) : IOtherClassChildHost
{
    [Workflow(Name = ChildNames.Child)]
    public async Task<int> ChildAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return -n;
    }
}

file interface IChildTestSteps
{
    [Step]
    Task<int> AddOneAsync(int value);

    // A step that has the child workflow's name: only the kind of the recorded operation tells the two apart.
    [Step(Name = ChildNames.Child)]
    Task<int> NamedLikeTheChildAsync(int value);

    // A step whose body starts a workflow: refused (D1).
    [Step]
    Task<string> StartFromAStepAsync(int value);

    // A step whose body signals ParentContext.StepEntered and waits for ParentContext.StepRelease.
    [Step]
    Task<int> HeldStepAsync(int value);

    // Steps that await ParentContext.Live, with retries: an async body, and one that blocks, so that its exception
    // leaves the method itself and reaches the step through reflection.
    [Step(RetriesAllowed = true, MaxAttempts = 3, IntervalSeconds = 0)]
    Task<string> AwaitLiveHandleAsync(int value);

    [Step(RetriesAllowed = true, MaxAttempts = 3, IntervalSeconds = 0)]
    Task<string> AwaitLiveHandleBlockingAsync(int value);
}

file sealed class ParentContext
{
    public Dbos Dbos { get; set; } = null!;
    public IChildTestSteps Steps { get; set; } = null!;
    public TaskCompletionSource StepEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StepRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<string>? Live { get; set; }
}

file sealed class ChildTestSteps(ParentContext context) : IChildTestSteps
{
    private int _named;

    public int NamedLikeTheChildEntries => Volatile.Read(ref _named);

    public Task<int> AddOneAsync(int value) => Task.FromResult(value + 1);

    public Task<int> NamedLikeTheChildAsync(int value)
    {
        Interlocked.Increment(ref _named);
        return Task.FromResult(value);
    }

    public async Task<string> StartFromAStepAsync(int value)
    {
        var handle = await ChildWorkflowScenarios.StartChild(context.Dbos, value);
        return handle.WorkflowId;
    }

    public async Task<int> HeldStepAsync(int value)
    {
        context.StepEntered.TrySetResult();
        await context.StepRelease.Task;
        return value;
    }

    private int _awaits;

    public int Awaits => Volatile.Read(ref _awaits);

    public async Task<string> AwaitLiveHandleAsync(int value)
    {
        Interlocked.Increment(ref _awaits);
        return await context.Live!;
    }

    public Task<string> AwaitLiveHandleBlockingAsync(int value)
    {
        Interlocked.Increment(ref _awaits);
        return Task.FromResult(context.Live!.GetAwaiter().GetResult());
    }
}

file interface IParentHost
{
    Task<string> ParentAsync(int n);
}

// The parent's body is the test's: each DBOS instance of a test can give its own (the same code, or a changed one).
[WorkflowClassName(ChildNames.ParentClass)]
file sealed class ParentHost(Func<ParentContext, int, Task<string>> body, ParentContext context) : IParentHost
{
    [Workflow(Name = ChildNames.Parent)]
    public Task<string> ParentAsync(int n) => body(context, n);
}

// A fault that the start's seams throw, which no retry takes.
file sealed class ChildStartFault : Exception
{
    public ChildStartFault() : base("a fault of the test inside the child start") { }
}
#pragma warning restore CA1812

// One DBOS instance with the test's workflows, launched under an executor ID.
file sealed class ChildProcess(Dbos dbos, ParentContext context, ChildTestSteps steps) : IAsyncDisposable
{
    public Dbos Dbos { get; } = dbos;
    public ParentContext Context { get; } = context;
    public ChildTestSteps Steps { get; } = steps;

    public ValueTask DisposeAsync() => Dbos.DisposeAsync();
}

// ── Shared parameterized logic ────────────────────────────────────────────────

file static class ChildWorkflowScenarios
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // The Postgres tests share one schema, and a launch recovers every PENDING workflow of its executor ID: a fresh
    // executor ID per test keeps one test's held workflows out of the next one.
    private static string NewExecutorId() => $"child-test-{Guid.NewGuid():N}";

    private static string NewId(string what) => $"{what}-{Guid.NewGuid():N}";

    public static Task<WorkflowHandle<int>> StartChild(
        Dbos dbos, int n, StartWorkflowOptions? options = null, string name = ChildNames.Child,
        string className = ChildNames.ChildClass, string? instance = null) =>
        dbos.StartWorkflowAsync<int>(name, className, instance, [n], options);

    private static Task<WorkflowHandle<string>> StartContextChild(Dbos dbos, StartWorkflowOptions options) =>
        dbos.StartWorkflowAsync<string>(ChildNames.ContextChild, ChildNames.ChildClass, null, [0], options);

    // A bare row of another workflow (or of the given name), written from outside DBOS (with a queue and deduplication
    // ID, ENQUEUED).
    private static Task InsertRowAsync(
        ChildWorkflowDialect dialect, string workflowId, string? queueName = null, string? deduplicationId = null,
        string name = ChildNames.OtherChild) =>
        dialect.Execute(
            "INSERT INTO {T}workflow_status (workflow_uuid, status, name, class_name, queue_name, deduplication_id, created_at, updated_at) " +
            "VALUES (@Id, @Status, @Name, @Class, @Queue, @Dedup, 1, 1)",
            [("Id", workflowId), ("Status", queueName is null ? "SUCCESS" : "ENQUEUED"), ("Name", name),
             ("Class", ChildNames.ChildClass), ("Queue", queueName), ("Dedup", deduplicationId)]);

    private static Task DeleteRowAsync(ChildWorkflowDialect dialect, string workflowId) =>
        dialect.Execute("DELETE FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", workflowId)]);

    private static Task<WorkflowHandle<string>> StartParent(Dbos dbos, int n = 1, StartWorkflowOptions? options = null) =>
        dbos.StartWorkflowAsync<string>(ChildNames.Parent, ChildNames.ParentClass, null, [n], options);

    private static Task<ChildProcess> LaunchAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        Action<SystemDatabase>? configure = null,
        params Queue[] queues) =>
        LaunchAsync(dialect, executorId, counters, parentBody, serializer: null, configure, queues);

    // The same, with the instance's serializer (null: the default one).
    private static async Task<ChildProcess> LaunchAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        IDbosSerializer? serializer,
        Action<SystemDatabase>? configure = null,
        params Queue[] queues)
    {
        var dbos = dialect.NewBuilder()
            .WithOptions(o => o with { ExecutorId = executorId, Migrate = false, Serializer = serializer ?? o.Serializer })
            .UseSystemDatabase(serializer =>
            {
                var database = dialect.NewDatabase(serializer);
                configure?.Invoke(database);
                return database;
            })
            .Build();
        var context = new ParentContext { Dbos = dbos };
        var steps = new ChildTestSteps(context);
        context.Steps = dbos.RegisterProxy<IChildTestSteps>(steps);
        dbos.RegisterProxy<IChildHost>(new ChildHost(counters));
        dbos.RegisterProxy<IChildHost>(new ChildHost(counters), ChildNames.SecondInstance);
        dbos.RegisterProxy<IOtherClassChildHost>(new OtherClassChildHost(counters));
        dbos.RegisterProxy<IParentHost>(new ParentHost(parentBody, context));
        foreach (var queue in queues)
            dbos.RegisterQueue(queue);
        await dbos.LaunchAsync();
        return new ChildProcess(dbos, context, steps);
    }

    // A simulated restart, first half: runs a parent until its body has done what the test needs (`untilHeld`), holds
    // the body there, and disposes the DBOS instance, leaving the parent PENDING for the next launch under the same
    // executor ID. A failure in `untilHeld` fails the test with its own exception.
    private static async Task<string> RunUntilHeldAndStopAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task> untilHeld,
        Action<SystemDatabase>? configure = null)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var stopping = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            try
            {
                await untilHeld(c, n);
            }
            catch (Exception ex)
            {
                reached.TrySetException(ex);
                throw;
            }
            reached.TrySetResult();
            return await never.Task;
        }, configure);
        var parent = await StartParent(stopping.Dbos);
        await reached.Task.WaitAsync(Wait);
        var status = await stopping.Dbos.GetWorkflowStatusAsync(parent.WorkflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        return parent.WorkflowId;
    }

    private static Task<IReadOnlyList<WorkflowStatus>> ChildrenOf(Dbos dbos, string parentId, int? limit = null, int? offset = null, bool? sortDesc = null) =>
        dbos.ListWorkflowsAsync(new ListWorkflowsInput
        {
            ParentWorkflowId = [parentId],
            Limit = limit,
            Offset = offset,
            SortDesc = sortDesc,
        });

    private static async Task<long> CountAsync(ChildWorkflowDialect dialect, string sql, params (string Name, object? Value)[] parameters) =>
        Convert.ToInt64(await dialect.Scalar(sql, parameters), System.Globalization.CultureInfo.InvariantCulture);

    // ── C1, C2, C3: the start is recorded ─────────────────────────────────────

    // A start in a body takes the parent's next function ID; the child's ID is derived from the parent's ID and that
    // function ID; the child's row names its parent; the parent's operation names the child.
    public static async Task AStartInABodyIsRecordedInItsParent(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var before = await c.Steps.AddOneAsync(n);
            var child = await StartChild(c.Dbos, before);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        var parent = await StartParent(process.Dbos, 4);
        var childId = $"{parent.WorkflowId}-1";

        Assert.Equal($"{childId}=50", await parent.GetResultAsync().WaitAsync(Wait));
        var child = await process.Dbos.GetWorkflowStatusAsync(childId);
        Assert.Equal(WorkflowState.Success, child!.Status);
        Assert.Equal(parent.WorkflowId, child.ParentWorkflowId);
        Assert.Equal(((TimeSpan?)null, (DateTimeOffset?)null), (child.Timeout, child.Deadline));
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal([0, 1], steps.Select(s => s.FunctionId));
        Assert.Null(steps[0].ChildWorkflowId);
        Assert.Equal(ChildNames.Child, steps[1].FunctionName);
        Assert.Equal(childId, steps[1].ChildWorkflowId);
        Assert.Null(steps[1].Error);
        Assert.Equal([childId], (await ChildrenOf(process.Dbos, parent.WorkflowId)).Select(w => w.WorkflowId));
        Assert.Equal(1, counters.Entries(childId));
    }

    // A given ID is the child's ID, recorded the same way.
    public static async Task AGivenChildIdIsUsedAndRecorded(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var givenId = NewId("given");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(givenId));
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        var parent = await StartParent(process.Dbos, 2);

        Assert.Equal($"{givenId}=20", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(parent.WorkflowId, (await process.Dbos.GetWorkflowStatusAsync(givenId))!.ParentWorkflowId);
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal((0, ChildNames.Child, givenId), (step.FunctionId, step.FunctionName, step.ChildWorkflowId));
        Assert.Equal(1, counters.Entries(givenId));
    }

    // A child started on a queue is recorded the same way, and its queue runs it.
    public static async Task AnEnqueuedChildIsRecordedAndRunByItsQueue(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var queue = new Queue(NewId("child-queue"));
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(queue));
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }, configure: null, queue);

        var parent = await StartParent(process.Dbos, 3);
        var childId = $"{parent.WorkflowId}-0";

        Assert.Equal($"{childId}=30", await parent.GetResultAsync().WaitAsync(Wait));
        var child = await process.Dbos.GetWorkflowStatusAsync(childId);
        Assert.Equal((queue.Name, parent.WorkflowId), (child!.QueueName, child.ParentWorkflowId));
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal(childId, step.ChildWorkflowId);
        Assert.Equal(1, counters.Entries(childId));
    }

    // N2: a child without a timeout or deadline of its own takes its parent's deadline (never its timeout); a deadline,
    // a timeout or Timeout.None given for the call is its own, as Java's resolveTimeoutAndDeadline. Queued the same.
    // D108-17: a direct child's own timeout runs from its insert (Java's insertWorkflowStatus): its stored deadline is its
    // created_at plus the timeout; a queued child's runs from its claim.
    public static async Task AChildTakesItsParentsDeadlineUnlessItsCallSetsOne(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var queue = new Queue(NewId("deadline-queue"));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var parentDeadline = DateTimeOffset.FromUnixTimeMilliseconds(now + 3_600_000);
        var ownDeadline = DateTimeOffset.FromUnixTimeMilliseconds(now + 7_200_000);
        var ownTimeout = TimeSpan.FromMinutes(10);
        var unserved = NewId("unserved-queue"); // no DBOS instance serves it: its child is never claimed
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            await StartChild(c.Dbos, n, new StartWorkflowOptions { QueueName = unserved, Timeout = WorkflowTimeout.Of(ownTimeout) });
            var handles = new[]
            {
                await StartChild(c.Dbos, n),
                await StartChild(c.Dbos, n, new StartWorkflowOptions { Timeout = new WorkflowTimeout.Inherit() }),
                await StartChild(c.Dbos, n, new StartWorkflowOptions { Timeout = WorkflowTimeout.Of(ownTimeout) }),
                await StartChild(c.Dbos, n, new StartWorkflowOptions().WithNoTimeout()),
                await StartChild(c.Dbos, n, new StartWorkflowOptions { Deadline = ownDeadline, Timeout = WorkflowTimeout.Of(ownTimeout) }),
                await StartChild(c.Dbos, n, new StartWorkflowOptions(queue)),
                await StartChild(c.Dbos, n, new StartWorkflowOptions(queue) { Timeout = WorkflowTimeout.Of(ownTimeout) }),
            };
            await Task.WhenAll(handles.Select(h => h.GetResultAsync()));
            return "done";
        }, configure: null, queue);

        var parent = await StartParent(process.Dbos, 1, new StartWorkflowOptions { Deadline = parentDeadline });

        Assert.Equal("done", await parent.GetResultAsync().WaitAsync(Wait));
        var ended = DateTimeOffset.UtcNow;
        async Task<WorkflowStatus> StatusOf(int functionId) =>
            (await process.Dbos.GetWorkflowStatusAsync($"{parent.WorkflowId}-{functionId}"))!;
        async Task<(TimeSpan?, DateTimeOffset?)> TimeoutOf(int functionId)
        {
            var status = await StatusOf(functionId);
            return (status.Timeout, status.Deadline);
        }
        Assert.Equal((ownTimeout, null), await TimeoutOf(0)); // queued and not claimed: no deadline yet
        Assert.Equal((null, parentDeadline), await TimeoutOf(1));
        Assert.Equal((null, parentDeadline), await TimeoutOf(2));
        var direct = await StatusOf(3);
        Assert.Equal((ownTimeout, direct.CreatedAt + ownTimeout), (direct.Timeout, direct.Deadline));
        Assert.Equal((null, null), await TimeoutOf(4));
        Assert.Equal((null, ownDeadline), await TimeoutOf(5));
        Assert.Equal((null, parentDeadline), await TimeoutOf(6)); // also after its queue's claim
        var queued = await StatusOf(7);
        Assert.Equal(ownTimeout, queued.Timeout);
        Assert.InRange(queued.Deadline!.Value, queued.CreatedAt!.Value + ownTimeout, ended + ownTimeout);
    }

    // D108-17: a deadline stops at the last millisecond a DateTimeOffset holds: a child's timeout past it is stored as
    // that deadline, and a parent's deadline there is read back for the children that inherit it. D108-20: the same for
    // a queued child, whose claim computes its deadline, and so for a top-level queued workflow (the claim is shared):
    // each is admitted and runs.
    public static async Task AChildsDeadlineStopsAtTheLastOneADateTimeOffsetHolds(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var latest = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());
        var longestTimeout = WorkflowTimeout.Of(TimeSpan.MaxValue);
        var queue = new Queue(NewId("edge-queue"));
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var inheriting = await StartChild(c.Dbos, n);
            var longest = await StartChild(c.Dbos, n, new StartWorkflowOptions { Timeout = longestTimeout });
            var queued = await StartChild(c.Dbos, n, new StartWorkflowOptions(queue) { Timeout = longestTimeout });
            await Task.WhenAll(inheriting.GetResultAsync(), longest.GetResultAsync(), queued.GetResultAsync());
            return "done";
        }, configure: null, queue);

        var parent = await StartParent(process.Dbos, 1, new StartWorkflowOptions { Deadline = latest });
        var topLevel = await StartChild(process.Dbos, 4, new StartWorkflowOptions(queue) { Timeout = longestTimeout });

        Assert.Equal("done", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(40, await topLevel.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(latest, (await process.Dbos.GetWorkflowStatusAsync(parent.WorkflowId))!.Deadline);
        Assert.Equal(latest, (await process.Dbos.GetWorkflowStatusAsync($"{parent.WorkflowId}-0"))!.Deadline);
        foreach (var id in new[] { $"{parent.WorkflowId}-1", $"{parent.WorkflowId}-2", topLevel.WorkflowId })
        {
            var status = (await process.Dbos.GetWorkflowStatusAsync(id))!;
            Assert.Equal((latest, TimeSpan.FromMilliseconds((long)TimeSpan.MaxValue.TotalMilliseconds)), (status.Deadline, status.Timeout));
        }
    }

    // D108-15: a child's body sees one context however it came to run: started directly, claimed from its queue, or
    // recovered after a simulated restart (through a claim too): no public Parent, Timeout or Deadline, and the
    // internal DeadlineEpochMs (which its own children inherit) is its row's stored deadline.
    public static async Task AChildBodySeesOneContextWhetherStartedDirectlyQueuedOrRecovered(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var queue = new Queue(NewId("context-queue"));
        var timeout = new StartWorkflowOptions { Timeout = WorkflowTimeout.Of(TimeSpan.FromMinutes(10)) };
        async Task<string> StoredDeadline(Dbos dbos, string workflowId) =>
            (await dbos.GetWorkflowStatusAsync(workflowId))!.Deadline!.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        await using (var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, _) =>
        {
            var direct = await StartContextChild(c.Dbos, timeout);
            var queued = await StartContextChild(c.Dbos, timeout with { QueueName = queue.Name });
            return $"{await direct.GetResultAsync()}#{await queued.GetResultAsync()}";
        }, configure: null, queue))
        {
            var parent = await StartParent(process.Dbos);
            var seen = (await parent.GetResultAsync().WaitAsync(Wait)).Split('#');
            Assert.Equal($"-|-|-|{await StoredDeadline(process.Dbos, $"{parent.WorkflowId}-0")}", seen[0]);
            Assert.Equal($"-|-|-|{await StoredDeadline(process.Dbos, $"{parent.WorkflowId}-1")}", seen[1]);
        }

        // Recovered: the child's first run is held when its DBOS instance is disposed; the next launch claims it again.
        var executorId = NewExecutorId();
        counters.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, _) =>
        {
            var child = await StartContextChild(c.Dbos, timeout);
            await counters.Entered(child.WorkflowId).WaitAsync(Wait);
        });
        counters.Hold = null;
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, _) =>
        {
            var child = await StartContextChild(c.Dbos, timeout);
            return await child.GetResultAsync();
        });

        Assert.Equal($"-|-|-|{await StoredDeadline(restarted.Dbos, $"{parentId}-0")}",
            await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(2, counters.Entries($"{parentId}-0"));
    }

    // ── C2: replay ────────────────────────────────────────────────────────────

    // A replay of the parent after a simulated restart reads its recorded start: it gets the same child and starts no
    // second one.
    public static async Task AReplayAfterARestartAttachesToTheRecordedChild(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            await child.GetResultAsync();
        });
        var childId = $"{parentId}-0";
        Assert.Equal(1, counters.Entries(childId));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        Assert.Equal($"{childId}=10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries(childId));
        Assert.Single(await ChildrenOf(restarted.Dbos, parentId));
        Assert.Single(await restarted.Dbos.ListWorkflowStepsAsync(parentId));
    }

    // A replay whose recorded child still runs, held by another executor (the parent's child, claimed from a queue
    // that only that executor serves): the replay returns a handle on it and neither runs it nor takes it. Its owner
    // token, executor and attempts stay; its body ran once; its end reaches the replayed parent.
    public static async Task AReplayAttachesToALiveChildWithoutTakingIt(ChildWorkflowDialect dialect)
    {
        var parentExecutor = NewExecutorId();
        var counters = new ChildCounters { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var queue = new Queue(NewId("live-queue"));
        // The recovered parent returns to the internal queue, which every instance polls: the runner may replay it as
        // well as the restarted instance, so both have the replaying body.
        var replayed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> Replay(ParentContext c, int n)
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(queue));
            replayed.TrySetResult(child.WorkflowId);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }
        await using var runner = await LaunchAsync(dialect, NewExecutorId(), counters, Replay, configure: null, queue);
        var parentId = await RunUntilHeldAndStopAsync(dialect, parentExecutor, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(queue));
            await counters.Entered(child.WorkflowId).WaitAsync(Wait);
        });
        var childId = $"{parentId}-0";
        const string RowSql = "SELECT owner_xid || '/' || executor_id || '/' || CAST(recovery_attempts AS TEXT) || '/' || status FROM {T}workflow_status WHERE workflow_uuid = @Id";
        var before = (string?)await dialect.Scalar(RowSql, [("Id", childId)]);
        Assert.EndsWith("/PENDING", before);

        await using var restarted = await LaunchAsync(dialect, parentExecutor, counters, Replay);

        Assert.Equal(childId, await replayed.Task.WaitAsync(Wait));
        Assert.Equal(before, (string?)await dialect.Scalar(RowSql, [("Id", childId)]));
        counters.Hold.SetResult();
        Assert.Equal($"{childId}=10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries(childId));
        Assert.Single(await restarted.Dbos.ListWorkflowStepsAsync(parentId));
    }

    // A start that fails inside its transaction, after both writes and before the commit, leaves neither the child's row
    // nor the parent's record; the replay then starts the child, once.
    public static async Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var faulted = false;
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            await Assert.ThrowsAsync<ChildStartFault>(() => StartChild(c.Dbos, n));
            faulted = true;
        }, configure: db => db.ChildStartBeforeCommit = _ => throw new ChildStartFault());
        var childId = $"{parentId}-0";
        Assert.True(faulted);
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE workflow_uuid = @Id", ("Id", childId)));
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}operation_outputs WHERE workflow_uuid = @Id", ("Id", parentId)));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        Assert.Equal($"{childId}=10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries(childId));
        Assert.Single(await ChildrenOf(restarted.Dbos, parentId));
        Assert.Single(await restarted.Dbos.ListWorkflowStepsAsync(parentId));
    }

    // DC-6: the start commits, and its acknowledgement is lost (one retryable fault after the commit, when both writes
    // are visible to another connection). The retry finds the parent's operation that its own token wrote, and launches
    // the child that it committed: once.
    public static async Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var executorId = NewExecutorId();
        var injected = 0;
        var visibleAtTheFault = (Children: -1L, Operations: -1L);
        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }, configure: db => db.ChildStartAfterCommit = async _ =>
        {
            if (Interlocked.CompareExchange(ref injected, 1, 0) != 0)
                return;
            visibleAtTheFault = (
                await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE executor_id = @E AND parent_workflow_id IS NOT NULL", ("E", executorId)),
                await CountAsync(dialect, """
                    SELECT COUNT(*) FROM {T}operation_outputs o JOIN {T}workflow_status w ON o.workflow_uuid = w.workflow_uuid
                    WHERE w.executor_id = @E AND o.child_workflow_id IS NOT NULL
                    """, ("E", executorId)));
            throw dialect.RetryableFault();
        });

        var parent = await StartParent(process.Dbos, 5);
        var childId = $"{parent.WorkflowId}-0";

        Assert.Equal($"{childId}=50", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(1, Volatile.Read(ref injected));
        Assert.Equal((1L, 1L), visibleAtTheFault);
        Assert.Equal(1, counters.Entries(childId));
        var child = await process.Dbos.GetWorkflowStatusAsync(childId);
        Assert.Equal((WorkflowState.Success, parent.WorkflowId), (child!.Status, child.ParentWorkflowId));
        Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
    }

    // ── C8 / DC-1: the fence ──────────────────────────────────────────────────

    // A parent whose execution no longer owns it (cancelled since) starts nothing: no child row, no record, and its body
    // gets DbosWorkflowOwnershipLostException.
    public static async Task AStartOfAParentThatLostItsOwnershipWritesNothing(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var beforeStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            beforeStart.TrySetResult();
            await release.Task;
            try
            {
                await StartChild(c.Dbos, n);
                outcome.TrySetResult("started");
            }
            catch (DbosWorkflowOwnershipLostException ex)
            {
                outcome.TrySetResult($"lost {ex.WorkflowId}");
            }
            return "done";
        });

        var parent = await StartParent(process.Dbos);
        await beforeStart.Task.WaitAsync(Wait);
        await process.Dbos.CancelWorkflowAsync(parent.WorkflowId);
        release.SetResult();

        Assert.Equal($"lost {parent.WorkflowId}", await outcome.Task.WaitAsync(Wait));
        Assert.Null(await process.Dbos.GetWorkflowStatusAsync($"{parent.WorkflowId}-0"));
        Assert.Empty(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Empty(await ChildrenOf(process.Dbos, parent.WorkflowId));
    }

    // The fence holds from before the writes until the commit: with the start held after both writes, another writer
    // cannot take the parent's row, and another connection sees neither write; a cancel issued then ends after the
    // start committed both. (The body is held after the start, so the cancel finds the parent PENDING.)
    public static async Task TheFenceHoldsTheParentUntilTheStartCommits(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var atTheSeam = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterTheStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            await StartChild(c.Dbos, n);
            return await afterTheStart.Task;
        }, configure: db => db.ChildStartBeforeCommit = async _ =>
        {
            atTheSeam.TrySetResult();
            await release.Task;
        });

        var parent = await StartParent(process.Dbos);
        var childId = $"{parent.WorkflowId}-0";
        await atTheSeam.Task.WaitAsync(Wait);

        Assert.True(await dialect.RowIsLocked(parent.WorkflowId));
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE workflow_uuid = @Id", ("Id", childId)));
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}operation_outputs WHERE workflow_uuid = @Id", ("Id", parent.WorkflowId)));
        // From another flow: on SQLite a writer waits for the lock in its caller's thread.
        var cancel = Task.Run(() => process.Dbos.CancelWorkflowAsync(parent.WorkflowId));
        release.SetResult();
        await cancel.WaitAsync(Wait);

        Assert.Equal(parent.WorkflowId, (await process.Dbos.GetWorkflowStatusAsync(childId))!.ParentWorkflowId);
        Assert.Equal(childId, Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId)).ChildWorkflowId);
        Assert.Equal(WorkflowState.Cancelled, (await process.Dbos.GetWorkflowStatusAsync(parent.WorkflowId))!.Status);
        afterTheStart.SetResult("released");
    }

    // ── DC-3: the recorded operation's kind and name; reservations ────────────

    // A replay that starts another workflow where the first run started a child is refused, and starts nothing.
    public static async Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => await StartChild(c.Dbos, n));

        DbosUnexpectedStepException? refused = null;
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => StartChild(c.Dbos, n, name: ChildNames.OtherChild));
            return "refused";
        });

        Assert.Equal("refused", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal((0, ChildNames.OtherChild, ChildNames.Child), (refused!.StepId, refused.AttemptedName, refused.RecordedName));
        Assert.Equal([$"{parentId}-0"], (await ChildrenOf(restarted.Dbos, parentId)).Select(w => w.WorkflowId));
    }

    // A replay that starts a child where the first run recorded a step of the same name is refused: the kinds differ.
    public static async Task AReplayThatStartsAChildWhereAStepRanIsRefused(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => await c.Steps.NamedLikeTheChildAsync(n));

        DbosUnexpectedStepException? refused = null;
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => StartChild(c.Dbos, n));
            return "refused";
        });

        Assert.Equal("refused", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal((0, "child (a child workflow start)", "child (a step)"), (refused!.StepId, refused.AttemptedName, refused.RecordedName));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync($"{parentId}-0"));
        Assert.Empty(await ChildrenOf(restarted.Dbos, parentId));
    }

    // A replay that runs a step where the first run started a child of the same name is refused, before the step body.
    public static async Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => await StartChild(c.Dbos, n));

        DbosUnexpectedStepException? refused = null;
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => c.Steps.NamedLikeTheChildAsync(n));
            return "refused";
        });

        Assert.Equal("refused", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal((0, "child (a step)", "child (a child workflow start)"), (refused!.StepId, refused.AttemptedName, refused.RecordedName));
        Assert.Equal(0, restarted.Steps.NamedLikeTheChildEntries);
    }

    // DC-3: siblings of one name, started one after the other without waiting in between, take their function IDs in
    // the order of the calls; a replay gives each call its own child, with given IDs and with derived ones.
    public static async Task SiblingsOfOneNameReplayToTheirOwnChildren(ChildWorkflowDialect dialect, bool givenIds)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var prefix = NewId("sibling");
        async Task<string> StartThree(ParentContext c)
        {
            var starts = Enumerable.Range(0, 3)
                .Select(i => StartChild(c.Dbos, i, givenIds ? new StartWorkflowOptions($"{prefix}-{i}") : null))
                .ToList();
            var handles = await Task.WhenAll(starts);
            var results = await Task.WhenAll(handles.Select(h => h.GetResultAsync()));
            return string.Join(",", handles.Zip(results, (h, r) => $"{h.WorkflowId}={r}"));
        }

        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, _) => await StartThree(c));
        await using var restarted = await LaunchAsync(dialect, executorId, counters, (c, _) => StartThree(c));

        var ids = Enumerable.Range(0, 3).Select(i => givenIds ? $"{prefix}-{i}" : $"{parentId}-{i}").ToList();
        Assert.Equal(string.Join(",", ids.Select((id, i) => $"{id}={i * 10}")),
            await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.All(ids, id => Assert.Equal(1, counters.Entries(id)));
        Assert.Equal(ids, (await restarted.Dbos.ListWorkflowStepsAsync(parentId)).Select(s => s.ChildWorkflowId));
        Assert.Equal(3, (await ChildrenOf(restarted.Dbos, parentId)).Count);
    }

    // DC-3: starts in separate flows of one body that overlap (each is held before its transaction until all three are,
    // so all three took their function IDs and none has done any I/O) each take their own function ID, at the call:
    // each flow's handle is the child of its own input, recorded at the function ID its ID names.
    public static async Task OverlappingStartsInSeparateFlowsTakeDistinctFunctionIds(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var held = 0;
        var allHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, _) =>
        {
            var flows = Enumerable.Range(1, 3).Select(i => Task.Run(async () =>
            {
                var handle = await StartChild(c.Dbos, i);
                return $"{i}:{handle.WorkflowId}:{await handle.GetResultAsync()}";
            }));
            return string.Join(",", await Task.WhenAll(flows));
        }, configure: db => db.ChildStartBeforeTransaction = async ct =>
        {
            if (Interlocked.Increment(ref held) == 3)
                allHeld.TrySetResult();
            await allHeld.Task.WaitAsync(Wait, ct);
        });

        var parent = await StartParent(process.Dbos);
        var flowsSeen = (await parent.GetResultAsync().WaitAsync(Wait)).Split(',').Select(f => f.Split(':')).ToList();

        Assert.Equal(3, flowsSeen.Count);
        Assert.All(flowsSeen, f => Assert.Equal($"{int.Parse(f[0], System.Globalization.CultureInfo.InvariantCulture) * 10}", f[2]));
        Assert.Equal(
            Enumerable.Range(0, 3).Select(n => $"{parent.WorkflowId}-{n}"),
            flowsSeen.Select(f => f[1]).Order(StringComparer.Ordinal));
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal(steps.Select(s => $"{parent.WorkflowId}-{s.FunctionId}"), steps.Select(s => s.ChildWorkflowId));
    }

    // ── DC-2 / N6: found rows and recorded refusals ───────────────────────────

    // A child ID taken by a workflow of another name is a refusal that the parent records: its replay throws the same
    // refusal even after the row that caused it is gone.
    public static async Task AConflictingChildIdIsARecordedRefusal(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        string? firstRefusal = null;
        string parentId;
        {
            await using var holder = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"));
            var taken = await StartChild(holder.Dbos, 7, new StartWorkflowOptions(takenId), ChildNames.OtherChild);
            Assert.Equal(7, await taken.GetResultAsync().WaitAsync(Wait));
        }
        parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
            firstRefusal = refused.Message;
        });
        Assert.Contains($"same ID {takenId}", firstRefusal);
        Assert.NotNull(await dialect.Scalar("SELECT error FROM {T}operation_outputs WHERE workflow_uuid = @Id AND function_id = 0", [("Id", parentId)]));

        // The row that caused the refusal goes away: a start that is not replayed would now succeed.
        await dialect.Execute("DELETE FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", takenId)]);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
            return $"{refused.WorkflowId}|{refused.Message}";
        });

        Assert.Equal($"{takenId}|{firstRefusal}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync(takenId));
        Assert.Equal(1, counters.Entries(takenId)); // the one run of the workflow that took the ID, before
    }

    // The same for a found row of the same name in another class, or in another instance of the same class: a refusal,
    // recorded and replayed with its type, and the found row stays as it was.
    public static async Task AChildIdOfAnotherRegistrationIsARecordedRefusal(ChildWorkflowDialect dialect, string differs)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        await using (var holder = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused")))
        {
            var taken = differs == "class"
                ? await StartChild(holder.Dbos, 3, new StartWorkflowOptions(takenId), className: ChildNames.OtherClass)
                : await StartChild(holder.Dbos, 3, new StartWorkflowOptions(takenId), instance: ChildNames.SecondInstance);
            await taken.GetResultAsync().WaitAsync(Wait);
        }
        const string RowSql = "SELECT name || '/' || class_name || '/' || COALESCE(config_name, '') || '/' || status || '/' || COALESCE(parent_workflow_id, '') || '/' || CAST(updated_at AS TEXT) FROM {T}workflow_status WHERE workflow_uuid = @Id";
        var found = (string?)await dialect.Scalar(RowSql, [("Id", takenId)]);
        var expectedDetail = differs == "class" ? "class name" : "config name";

        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
            Assert.Contains(expectedDetail, refused.Message);
        });
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
            return refused.WorkflowId;
        });

        Assert.Equal(takenId, await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(found, (string?)await dialect.Scalar(RowSql, [("Id", takenId)]));
        var step = Assert.Single(await restarted.Dbos.ListWorkflowStepsAsync(parentId));
        Assert.Equal((ChildNames.Child, takenId), (step.FunctionName, step.ChildWorkflowId));
        Assert.NotNull(step.Error);
        Assert.Equal(1, counters.Entries(takenId));
    }

    // A start refused by a deduplication ID that another workflow holds is recorded, with the refused queue and
    // deduplication ID; after the holder is gone (dead-lettered, which frees its deduplication ID, or deleted) the replay
    // still gets the refusal, with the recorded queue and deduplication ID even though the replaying call passes other
    // ones (D108-11), and starts nothing.
    public static async Task ADeduplicationRefusalIsReplayedWithItsRecordedFieldsAfterItsHolderIsGone(ChildWorkflowDialect dialect, string gone)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        // No DBOS instance registers this queue, so its workflows stay ENQUEUED.
        var heldQueue = NewId("held-queue");
        var deduplicationId = NewId("dedup");
        var holderId = NewId("holder");
        var options = new StartWorkflowOptions { QueueName = heldQueue, DeduplicationId = deduplicationId };
        string? firstRefusal = null;
        await using (var holder = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused")))
            await StartChild(holder.Dbos, 1, options with { WorkflowId = holderId });

        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosQueueDuplicatedException>(() => StartChild(c.Dbos, n, options));
            firstRefusal = $"{refused.WorkflowId}/{refused.QueueName}/{refused.DeduplicationId}";
        });
        Assert.Equal($"{parentId}-0/{heldQueue}/{deduplicationId}", firstRefusal);

        // The holder is dead-lettered, as a claim past its attempts does it (its deduplication ID is freed), or deleted.
        if (gone == "dead-lettered")
            await dialect.Execute(
                "UPDATE {T}workflow_status SET status = 'MAX_RECOVERY_ATTEMPTS_EXCEEDED', deduplication_id = NULL WHERE workflow_uuid = @Id",
                [("Id", holderId)]);
        else
            await DeleteRowAsync(dialect, holderId);
        var changed = new StartWorkflowOptions { QueueName = NewId("other-queue"), DeduplicationId = NewId("other-dedup") };

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosQueueDuplicatedException>(() => StartChild(c.Dbos, n, changed));
            return $"{refused.WorkflowId}/{refused.QueueName}/{refused.DeduplicationId}";
        });

        Assert.Equal(firstRefusal, await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync($"{parentId}-0"));
        Assert.Empty(await ChildrenOf(restarted.Dbos, parentId));
    }

    // D108-13 (PostgreSQL, where each statement reads its own snapshot; SQLite's write lock keeps other writers out): a
    // row that kept the child's insert out, removed by another transaction before the start reads it, is no answer and
    // no refusal: the insert is tried again and takes. By the child's ID (no deduplication ID at all), or by the queue's
    // deduplication ID.
    public static async Task AConflictingRowThatVanishesBeforeItIsReadIsTriedAgain(ChildWorkflowDialect dialect, string by)
    {
        var counters = new ChildCounters();
        var byId = by == "id";
        var heldQueue = NewId("held-queue"); // no DBOS instance serves it
        var deduplicationId = NewId("dedup");
        var takenId = NewId("taken");
        if (byId)
            await InsertRowAsync(dialect, takenId);
        else
            await InsertRowAsync(dialect, takenId, heldQueue, deduplicationId);
        var options = byId
            ? new StartWorkflowOptions(takenId)
            : new StartWorkflowOptions { QueueName = heldQueue, DeduplicationId = deduplicationId };
        var attempts = new ConcurrentQueue<int>();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, options);
            return byId ? $"{child.WorkflowId}={await child.GetResultAsync()}" : child.WorkflowId;
        }, configure: db => db.ChildStartAfterInsert = async (attempt, _) =>
        {
            attempts.Enqueue(attempt);
            if (attempt == 1)
                await DeleteRowAsync(dialect, takenId);
        });

        var parent = await StartParent(process.Dbos, 2);

        var childId = byId ? takenId : $"{parent.WorkflowId}-0";
        Assert.Equal(byId ? $"{takenId}=20" : childId, await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([1, 2], attempts);
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal(childId, step.ChildWorkflowId);
        Assert.Null(step.Error);
        Assert.Null(step.Output);
        Assert.Equal(parent.WorkflowId, (await process.Dbos.GetWorkflowStatusAsync(childId))!.ParentWorkflowId);
    }

    // D108-13, D108-19: when the row is gone at the read after every insert, ChildInsertAttempts times, the start is a
    // race between two statements: transient. The database retries take it (each a new transaction, MaxRetries in all);
    // past them the start throws DbosWorkflowExecutionConflictException and records nothing (no refusal it never saw).
    // A parent that does not catch it is not ended by it: it stays PENDING, and its recovery after a simulated restart
    // starts the child at the same slot.
    public static async Task ARowThatVanishesAtEveryInsertLeavesTheParentToItsRecovery(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        var attempts = new ConcurrentQueue<int>();
        await InsertRowAsync(dialect, takenId);

        string parentId;
        await using (var racing = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)); // not caught
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }, configure: db =>
        {
            db.ChildStartBeforeInsert = async (_, _) =>
            {
                if (!attempts.IsEmpty) // the first insert meets the row inserted above
                    await InsertRowAsync(dialect, takenId);
            };
            db.ChildStartAfterInsert = async (attempt, _) =>
            {
                attempts.Enqueue(attempt);
                await DeleteRowAsync(dialect, takenId);
            };
        }))
        {
            var parent = await StartParent(racing.Dbos);
            parentId = parent.WorkflowId;
            var conflict = await Assert.ThrowsAsync<DbosWorkflowExecutionConflictException>(
                () => parent.GetResultAsync().WaitAsync(Wait));
            Assert.Equal(takenId, conflict.WorkflowId);
            Assert.Equal(WorkflowState.Pending, (await racing.Dbos.GetWorkflowStatusAsync(parentId))!.Status);
        }
        var oneTransaction = Enumerable.Range(1, WorkflowDao.ChildInsertAttempts).ToArray();
        Assert.Equal(Enumerable.Repeat(oneTransaction, SystemDatabase.MaxRetries).SelectMany(a => a), attempts);
        Assert.Equal(0L, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}operation_outputs WHERE workflow_uuid = @Id", ("Id", parentId)));
        Assert.Equal(0L, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE workflow_uuid = @Id", ("Id", takenId)));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(takenId));
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        Assert.Equal($"{takenId}=10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        var step = Assert.Single(await restarted.Dbos.ListWorkflowStepsAsync(parentId));
        Assert.Equal((0, takenId), (step.FunctionId, step.ChildWorkflowId));
        Assert.Null(step.Error);
        Assert.Equal(parentId, (await restarted.Dbos.GetWorkflowStatusAsync(takenId))!.ParentWorkflowId);
    }

    // D108-22 (PostgreSQL): a workflow starts a child and awaits the child's LIVE handle inside a step. The child is a
    // parent itself, whose own child start meets the race past the database retries: the child stays PENDING and its
    // live handle faults with the transient DbosWorkflowExecutionConflictException. The step neither retries nor
    // records it (an async step body, and a blocking one whose exception comes through reflection), so the outer
    // workflow stays PENDING too, with no checkpoint at the step; after a simulated restart both recover and end.
    public static async Task AStepThatAwaitsAChildsLiveHandleLetsTheRaceOut(ChildWorkflowDialect dialect, string stepBody)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        var attempts = new ConcurrentQueue<int>();
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // the inner start only
        await InsertRowAsync(dialect, takenId);
        // n = 1: the outer workflow; n = 2: its child, a parent itself.
        async Task<string> Body(ParentContext c, int n)
        {
            if (n == 2)
            {
                armed.TrySetResult();
                var grandchild = await StartChild(c.Dbos, n, new StartWorkflowOptions(takenId));
                return $"{grandchild.WorkflowId}={await grandchild.GetResultAsync()}";
            }
            var child = await c.Dbos.StartWorkflowAsync<string>(ChildNames.Parent, ChildNames.ParentClass, null, [2]);
            c.Live = child.GetResultAsync();
            return stepBody == "async"
                ? await c.Steps.AwaitLiveHandleAsync(n)
                : await c.Steps.AwaitLiveHandleBlockingAsync(n);
        }

        string outerId;
        await using (var racing = await LaunchAsync(dialect, executorId, counters, Body, configure: db =>
        {
            db.ChildStartBeforeInsert = async (_, _) =>
            {
                if (armed.Task.IsCompleted && !attempts.IsEmpty)
                    await InsertRowAsync(dialect, takenId);
            };
            db.ChildStartAfterInsert = async (attempt, _) =>
            {
                if (!armed.Task.IsCompleted)
                    return;
                attempts.Enqueue(attempt);
                await DeleteRowAsync(dialect, takenId);
            };
        }))
        {
            var outer = await StartParent(racing.Dbos);
            outerId = outer.WorkflowId;
            var conflict = await Assert.ThrowsAsync<DbosWorkflowExecutionConflictException>(
                () => outer.GetResultAsync().WaitAsync(Wait));
            Assert.Equal(takenId, conflict.WorkflowId);
            Assert.Equal(1, racing.Steps.Awaits);
            Assert.Equal(WorkflowState.Pending, (await racing.Dbos.GetWorkflowStatusAsync(outerId))!.Status);
            Assert.Equal(WorkflowState.Pending, (await racing.Dbos.GetWorkflowStatusAsync($"{outerId}-0"))!.Status);
            var start = Assert.Single(await racing.Dbos.ListWorkflowStepsAsync(outerId)); // no checkpoint at the step
            Assert.Equal((0, $"{outerId}-0"), (start.FunctionId, start.ChildWorkflowId));
        }
        Assert.Equal(WorkflowDao.ChildInsertAttempts * SystemDatabase.MaxRetries, attempts.Count);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal($"{takenId}=20", await restarted.Dbos.GetResultAsync<string>(outerId).WaitAsync(Wait));
        Assert.Equal($"{takenId}=20", await restarted.Dbos.GetResultAsync<string>($"{outerId}-0").WaitAsync(Wait));
        var steps = await restarted.Dbos.ListWorkflowStepsAsync(outerId);
        Assert.Equal(2, steps.Count);
        Assert.Null(steps[1].Error);
        Assert.Equal(1, restarted.Steps.Awaits);
    }

    // D108-19: a race that outlasts one transaction's attempts is taken by the database retries: the next transaction
    // inserts the child, and the parent sees nothing of the race.
    public static async Task ARaceThatOutlastsOneTransactionIsTakenByTheDatabaseRetries(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        var attempts = new ConcurrentQueue<int>();
        await InsertRowAsync(dialect, takenId);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(takenId));
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }, configure: db =>
        {
            // The first transaction's inserts each meet a row that is gone at the read; the next one's meets none.
            db.ChildStartBeforeInsert = async (_, _) =>
            {
                if (attempts.Count is > 0 and < WorkflowDao.ChildInsertAttempts)
                    await InsertRowAsync(dialect, takenId);
            };
            db.ChildStartAfterInsert = async (attempt, _) =>
            {
                attempts.Enqueue(attempt);
                if (attempts.Count <= WorkflowDao.ChildInsertAttempts)
                    await DeleteRowAsync(dialect, takenId);
            };
        });

        var parent = await StartParent(process.Dbos);

        Assert.Equal($"{takenId}=10", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([.. Enumerable.Range(1, WorkflowDao.ChildInsertAttempts), 1], attempts);
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal((0, takenId), (step.FunctionId, step.ChildWorkflowId));
        Assert.Null(step.Error);
        Assert.Equal(parent.WorkflowId, (await process.Dbos.GetWorkflowStatusAsync(takenId))!.ParentWorkflowId);
    }

    // D108-18 (PostgreSQL): the insert meets another workflow's deduplication ID; before the start reads, that row goes
    // and a row with the child's own ID appears, holding the same deduplication ID. The one read of both keys finds the
    // child's ID first: the start attaches the row (its registration matches) and records no deduplication refusal.
    public static async Task ARowWithTheChildsIdThatAppearsAfterTheInsertIsAttachedNotRefused(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var heldQueue = NewId("held-queue"); // no DBOS instance serves it
        var deduplicationId = NewId("dedup");
        var holderId = NewId("holder");
        var childId = NewId("child");
        var attempts = new ConcurrentQueue<int>();
        await InsertRowAsync(dialect, holderId, heldQueue, deduplicationId);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var options = new StartWorkflowOptions { WorkflowId = childId, QueueName = heldQueue, DeduplicationId = deduplicationId };
            return (await StartChild(c.Dbos, n, options)).WorkflowId;
        }, configure: db => db.ChildStartAfterInsert = async (attempt, _) =>
        {
            attempts.Enqueue(attempt);
            if (attempt != 1)
                return;
            await DeleteRowAsync(dialect, holderId);
            await InsertRowAsync(dialect, childId, heldQueue, deduplicationId, name: ChildNames.Child);
        });

        var parent = await StartParent(process.Dbos);

        Assert.Equal(childId, await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([1], attempts);
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal(childId, step.ChildWorkflowId);
        Assert.Null(step.Error);
        Assert.Null(step.Output);
        Assert.Null((await process.Dbos.GetWorkflowStatusAsync(childId))!.ParentWorkflowId); // attached, not adopted
    }

    // D108-18: a row with the child's ID wins over another workflow's row that holds the child's deduplication ID on its
    // queue, as Java's insert, whose conflict target is the ID: the start answers for the ID (here it attaches the row,
    // of the same registration) and records no deduplication refusal.
    public static async Task AFoundChildIdWinsOverAnotherRowsDeduplicationId(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var heldQueue = NewId("held-queue"); // no DBOS instance serves it
        var deduplicationId = NewId("dedup");
        var childId = NewId("child");
        await InsertRowAsync(dialect, NewId("holder"), heldQueue, deduplicationId);
        await InsertRowAsync(dialect, childId, name: ChildNames.Child);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var options = new StartWorkflowOptions { WorkflowId = childId, QueueName = heldQueue, DeduplicationId = deduplicationId };
            return (await StartChild(c.Dbos, n, options)).WorkflowId;
        });

        var parent = await StartParent(process.Dbos);

        Assert.Equal(childId, await parent.GetResultAsync().WaitAsync(Wait));
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal(childId, step.ChildWorkflowId);
        Assert.Null(step.Error);
    }

    // D108-12: the database's entry refuses a child start that does not come from the execution that owns the parent
    // (no owner token) or whose child row names another parent, before any statement, also when the parent's row is
    // PENDING with no token; and its fence refuses a token that the PENDING parent row does not hold (no token, or a
    // new execution's after a recovery), a row that holds the token but is no longer PENDING, and a gone row (its own
    // exception): nothing is written.
    public static async Task TheDatabaseRefusesAChildStartWithoutTheParentsTokenOrForAnotherParent(ChildWorkflowDialect dialect)
    {
        var parentId = NewId("parent");
        var childId = NewId("child");
        await dialect.Execute(
            "INSERT INTO {T}workflow_status (workflow_uuid, status, name, class_name, created_at, updated_at) VALUES (@Id, 'PENDING', @Name, @Class, 1, 1)",
            [("Id", parentId), ("Name", ChildNames.Parent), ("Class", ChildNames.ParentClass)]);
        var serializer = DbosJsonSerializer.Instance;
        WorkflowStatusInternal Child(string parentOfChild) => new(
            childId, ChildNames.Child, ChildNames.ChildClass, InstanceName: null, QueueName: null, DeduplicationId: null,
            Priority: null, QueuePartitionKey: null, Delay: null, AuthenticatedUser: null, AssumedRole: null,
            AuthenticatedRoles: null, Inputs: null, ExecutorId: "test", AppVersion: null, AppId: null, Timeout: null,
            Deadline: null, ParentWorkflowId: parentOfChild, Serialization: serializer.Name);
        await using var database = dialect.NewDatabase(serializer);

        foreach (var token in new[] { null, string.Empty })
        {
            var refused = await Assert.ThrowsAsync<ArgumentException>(() => database.StartChildWorkflowAsync(
                Child(parentId), new ChildStartParent(parentId, 0, token!, serializer), "child-token"));
            Assert.Equal("parent", refused.ParamName);
        }
        var another = await Assert.ThrowsAsync<ArgumentException>(() => database.StartChildWorkflowAsync(
            Child("another-parent"), new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token"));
        Assert.Equal("initStatus", another.ParamName);
        // The fence: a PENDING parent row that does not hold the call's token (none, or another execution's).
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => database.StartChildWorkflowAsync(
            Child(parentId), new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token"));
        await dialect.Execute("UPDATE {T}workflow_status SET owner_xid = 'new-token' WHERE workflow_uuid = @Id", [("Id", parentId)]);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => database.StartChildWorkflowAsync(
            Child(parentId), new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token"));
        // And a row that holds the call's token but is no longer PENDING.
        await dialect.Execute("UPDATE {T}workflow_status SET owner_xid = 'parent-token', status = 'CANCELLED' WHERE workflow_uuid = @Id", [("Id", parentId)]);
        await Assert.ThrowsAsync<DbosWorkflowOwnershipLostException>(() => database.StartChildWorkflowAsync(
            Child(parentId), new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token"));
        // And a parent whose row is gone.
        var goneId = NewId("gone-parent");
        var gone = await Assert.ThrowsAsync<DbosNonExistentWorkflowException>(() => database.StartChildWorkflowAsync(
            Child(goneId), new ChildStartParent(goneId, 0, "parent-token", serializer), "child-token"));
        Assert.Equal(goneId, gone.WorkflowId);

        Assert.Equal(0L, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE workflow_uuid = @Id", ("Id", childId)));
        Assert.Equal(0L, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}operation_outputs WHERE workflow_uuid = @Id", ("Id", parentId)));
    }

    // D108-17 at the database's entry: a deadline given with a timeout is the stored one (the timeout runs from the insert
    // only without a deadline, as Java's insertWorkflowStatus); a timeout alone runs from the insert.
    public static async Task TheDatabaseKeepsAGivenDeadlineOverATimeout(ChildWorkflowDialect dialect)
    {
        var parentId = NewId("parent");
        await dialect.Execute(
            "INSERT INTO {T}workflow_status (workflow_uuid, status, name, class_name, owner_xid, created_at, updated_at) VALUES (@Id, 'PENDING', @Name, @Class, 'parent-token', 1, 1)",
            [("Id", parentId), ("Name", ChildNames.Parent), ("Class", ChildNames.ParentClass)]);
        var serializer = DbosJsonSerializer.Instance;
        var timeout = TimeSpan.FromMinutes(10);
        var deadline = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000);
        WorkflowStatusInternal Child(string childId, DateTimeOffset? given) => new(
            childId, ChildNames.Child, ChildNames.ChildClass, InstanceName: null, QueueName: null, DeduplicationId: null,
            Priority: null, QueuePartitionKey: null, Delay: null, AuthenticatedUser: null, AssumedRole: null,
            AuthenticatedRoles: null, Inputs: null, ExecutorId: "test", AppVersion: null, AppId: null, Timeout: timeout,
            Deadline: given, ParentWorkflowId: parentId, Serialization: serializer.Name);
        await using var database = dialect.NewDatabase(serializer);

        var withDeadline = await database.StartChildWorkflowAsync(
            Child(NewId("child"), deadline), new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token");
        var timeoutOnly = await database.StartChildWorkflowAsync(
            Child(NewId("child"), null), new ChildStartParent(parentId, 1, "parent-token", serializer), "child-token");

        Assert.Equal(deadline.ToUnixTimeMilliseconds(), withDeadline.DeadlineEpochMs);
        var createdAt = Convert.ToInt64(await dialect.Scalar("SELECT created_at FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", timeoutOnly.ChildWorkflowId)]), CultureInfo.InvariantCulture);
        Assert.Equal(createdAt + (long)timeout.TotalMilliseconds, timeoutOnly.DeadlineEpochMs);
    }

    // N6: a found child that failed or was dead-lettered is attached: the start records the link and returns a handle,
    // and the end comes at the wait. A top-level start of the dead-lettered ID still throws, as before.
    public static async Task AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var failedId = NewId("failed");
        var deadId = NewId("dead");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, _) =>
        {
            var failed = await StartChild(c.Dbos, -1, new StartWorkflowOptions(failedId));
            var dead = await StartChild(c.Dbos, 1, new StartWorkflowOptions(deadId));
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => failed.GetResultAsync());
            var deadLettered = await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(() => dead.GetResultAsync());
            return $"{failure.Message}|{deadLettered.WorkflowId}";
        });
        var failedChild = await StartChild(process.Dbos, -1, new StartWorkflowOptions(failedId));
        await Assert.ThrowsAsync<InvalidOperationException>(() => failedChild.GetResultAsync().WaitAsync(Wait));
        var deadChild = await StartChild(process.Dbos, 1, new StartWorkflowOptions(deadId));
        Assert.Equal(10, await deadChild.GetResultAsync().WaitAsync(Wait));
        await dialect.Execute(
            "UPDATE {T}workflow_status SET status = 'MAX_RECOVERY_ATTEMPTS_EXCEEDED' WHERE workflow_uuid = @Id", [("Id", deadId)]);
        await Assert.ThrowsAsync<DbosMaxRecoveryAttemptsExceededException>(
            () => StartChild(process.Dbos, 1, new StartWorkflowOptions(deadId)));

        var parent = await StartParent(process.Dbos);

        Assert.Equal($"the child refuses -1|{deadId}", await parent.GetResultAsync().WaitAsync(Wait));
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal([failedId, deadId], steps.Select(s => s.ChildWorkflowId));
        Assert.All(steps, s => Assert.Null(s.Error));
        Assert.Equal((1, 1), (counters.Entries(failedId), counters.Entries(deadId)));
    }

    // A child ID that another parent started is attached, not adopted: its row keeps its parent, the list by the
    // second parent does not show it, and the second parent's operation still names it.
    public static async Task AChildOfAnotherParentIsAttachedNotAdopted(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var sharedId = NewId("shared");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n, new StartWorkflowOptions(sharedId));
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        var first = await StartParent(process.Dbos, 1);
        Assert.Equal($"{sharedId}=10", await first.GetResultAsync().WaitAsync(Wait));
        var second = await StartParent(process.Dbos, 1);
        Assert.Equal($"{sharedId}=10", await second.GetResultAsync().WaitAsync(Wait));

        Assert.Equal(first.WorkflowId, (await process.Dbos.GetWorkflowStatusAsync(sharedId))!.ParentWorkflowId);
        Assert.Single(await ChildrenOf(process.Dbos, first.WorkflowId));
        Assert.Empty(await ChildrenOf(process.Dbos, second.WorkflowId));
        Assert.Equal(sharedId, Assert.Single(await process.Dbos.ListWorkflowStepsAsync(second.WorkflowId)).ChildWorkflowId);
        Assert.Equal(1, counters.Entries(sharedId));
    }

    // ── D1: a start from a step is refused ────────────────────────────────────

    // A start from inside a step is refused (as Java): nothing is started or recorded for it, no function ID of the
    // parent is taken, and the step fails as with any exception of its body (its error is its record).
    public static async Task AStartFromAStepIsRefused(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var executorId = NewExecutorId();
        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var before = await c.Steps.AddOneAsync(n);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => c.Steps.StartFromAStepAsync(before));
            await c.Steps.AddOneAsync(before);
            return refused.Message;
        });

        var parent = await StartParent(process.Dbos, 1);
        var message = await parent.GetResultAsync().WaitAsync(Wait);

        Assert.Contains("Move the start into the workflow body", message);
        Assert.Contains($"inside step 1 of workflow {parent.WorkflowId}", message);
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal([0, 1, 2], steps.Select(s => s.FunctionId));
        Assert.Equal(nameof(IChildTestSteps.StartFromAStepAsync), steps[1].FunctionName);
        Assert.NotNull(steps[1].Error);
        Assert.All(steps, s => Assert.Null(s.ChildWorkflowId));
        Assert.Equal(0, counters.Total);
        Assert.Equal(1, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE executor_id = @E", ("E", executorId)));
    }

    // Only the flow that runs a step is in it: a start in another flow of the same body, while a step is held in its
    // body, is a child start.
    public static async Task AStartBesideAHeldStepIsAChildStart(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var step = c.Steps.HeldStepAsync(n);
            await c.StepEntered.Task;
            var child = await StartChild(c.Dbos, n);
            c.StepRelease.SetResult();
            return $"{await step}:{child.WorkflowId}={await child.GetResultAsync()}";
        });

        var parent = await StartParent(process.Dbos, 2);

        Assert.Equal($"2:{parent.WorkflowId}-1=20", await parent.GetResultAsync().WaitAsync(Wait));
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal([(0, (string?)null), (1, $"{parent.WorkflowId}-1")], steps.Select(s => (s.FunctionId, s.ChildWorkflowId)));
    }

    // A refusal is recorded in the parent row's format (the one of all its checkpoints), not in the executor's: a parent
    // started by an executor with the portable serializer, then recovered by one with the default serializer, records
    // its refused child start as portable.
    public static async Task ARefusalIsRecordedInTheParentRowsFormat(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        await InsertRowAsync(dialect, takenId); // another workflow's row: a conflict refusal
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string parentId;
        await using (var portable = await LaunchAsync(dialect, executorId, counters, async (_, _) =>
        {
            held.TrySetResult();
            return await never.Task;
        }, DbosPortableSerializer.Instance))
        {
            parentId = (await StartParent(portable.Dbos)).WorkflowId;
            await held.Task.WaitAsync(Wait);
        }

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
            (await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)))).WorkflowId);

        Assert.Equal(takenId, await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(DbosPortableSerializer.SerializerName, await dialect.Scalar(
            "SELECT serialization FROM {T}operation_outputs WHERE workflow_uuid = @Id AND function_id = 0", [("Id", parentId)]));
    }

    // DC-10: a start in a body through another DBOS instance than the one that runs the body is not a child start: an
    // unrelated workflow, which names no parent; the parent records nothing for it and takes no function ID.
    public static async Task AStartThroughAnotherInstanceInABodyIsNotAChild(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var other = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"));
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var unrelated = await StartChild(other.Dbos, n);
            var child = await StartChild(c.Dbos, n);
            return $"{unrelated.WorkflowId}|{await unrelated.GetResultAsync()}|{child.WorkflowId}";
        });

        var parent = await StartParent(process.Dbos, 3);

        var parts = (await parent.GetResultAsync().WaitAsync(Wait)).Split('|');
        Assert.Equal(("30", $"{parent.WorkflowId}-0"), (parts[1], parts[2])); // the child took function ID 0
        Assert.Null((await process.Dbos.GetWorkflowStatusAsync(parts[0]))!.ParentWorkflowId);
        var step = Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal($"{parent.WorkflowId}-0", step.ChildWorkflowId);
    }

    // A start outside any workflow is unchanged: a new ID, no parent.
    public static async Task AStartOutsideAWorkflowNamesNoParent(ChildWorkflowDialect dialect)
    {
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), (_, _) => Task.FromResult("unused"));

        var started = await StartChild(process.Dbos, 2);

        Assert.True(Guid.TryParse(started.WorkflowId, out _), started.WorkflowId);
        Assert.Equal(20, await started.GetResultAsync().WaitAsync(Wait));
        Assert.Null((await process.Dbos.GetWorkflowStatusAsync(started.WorkflowId))!.ParentWorkflowId);
    }

    // ── DC-9: rows that a 0.2.4 executor wrote ────────────────────────────────

    // A 0.2.4 parent whose body started a workflow (which took no function ID then), waited for it, ran its step, and was
    // stopped: its step is at function ID 0 (rows captured from 0.2.4, see Fixtures/ChildWorkflows). Recovered by this
    // version, its body's start takes function ID 0, finds the step there, and is refused with the typed mismatch,
    // before anything is written.
    public static async Task A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var ids = await V024Rows.LoadAsync(dialect, "after-step", executorId);
        DbosUnexpectedStepException? refused = null;

        // The body reads the refusal itself: a workflow's recorded error does not keep this type (DC-4, a later part).
        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => StartChild(c.Dbos, n));
            return "refused";
        });

        Assert.Equal("refused", await process.Dbos.GetResultAsync<string>(ids.ParentId).WaitAsync(Wait));
        Assert.Equal((0, "child (a child workflow start)", "AddOneAsync (a step)"), (refused!.StepId, refused.AttemptedName, refused.RecordedName));
        Assert.Null(await process.Dbos.GetWorkflowStatusAsync($"{ids.ParentId}-0"));
        Assert.Single(await process.Dbos.ListWorkflowStepsAsync(ids.ParentId));
        Assert.Equal(0, counters.Total);
    }

    // The same 0.2.4 parent, stopped after its start and before its step: nothing is at function ID 0, so this version's
    // start takes it and starts a second child beside the one 0.2.4 started. This is the known limit of a shifted slot
    // that the upgrade rule (README, "Known limits") names: drain such work before the upgrade.
    public static async Task A024ParentStoppedBeforeItsStepStartsASecondChild(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var ids = await V024Rows.LoadAsync(dialect, "before-step", executorId);

        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            var result = await child.GetResultAsync();
            await c.Steps.AddOneAsync(n);
            return $"{child.WorkflowId}={result}";
        });

        Assert.Equal($"{ids.ParentId}-0=10", await process.Dbos.GetResultAsync<string>(ids.ParentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries($"{ids.ParentId}-0"));
        Assert.Equal(WorkflowState.Success, (await process.Dbos.GetWorkflowStatusAsync(ids.ChildId))!.Status);
        Assert.Null((await process.Dbos.GetWorkflowStatusAsync(ids.ChildId))!.ParentWorkflowId);
    }

    // ── DC-13 / N4: the list by parent is paged, with a unique order ──────────

    // Children listed by their parent in pages: every child once, also when several have the same created_at (the
    // workflow ID breaks the tie, in the list's direction); rows with different created_at keep that order. The IDs are
    // given in a shuffled order, so an order of insertion is not the order of the IDs.
    public static async Task TheListByParentIsPagedInAUniqueOrder(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var prefix = NewId("tie");
        string[] shuffled = ["c", "a", "e", "b", "d"];
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, _) =>
        {
            foreach (var suffix in shuffled)
                await (await StartChild(c.Dbos, 1, new StartWorkflowOptions($"{prefix}-{suffix}"))).GetResultAsync();
            return "started";
        });
        var parent = await StartParent(process.Dbos);
        Assert.Equal("started", await parent.GetResultAsync().WaitAsync(Wait));
        var ascending = shuffled.Order(StringComparer.Ordinal).Select(s => $"{prefix}-{s}").ToList();

        // Same created_at for all: the order is the IDs', ascending or descending.
        await dialect.Execute("UPDATE {T}workflow_status SET created_at = 1000 WHERE parent_workflow_id = @Parent",
            [("Parent", parent.WorkflowId)]);
        async Task<List<string>> Pages(bool? sortDesc)
        {
            var seen = new List<string>();
            for (var offset = 0; offset < 6; offset += 2)
                seen.AddRange((await ChildrenOf(process.Dbos, parent.WorkflowId, limit: 2, offset: offset, sortDesc: sortDesc)).Select(w => w.WorkflowId!));
            return seen;
        }
        Assert.Equal(ascending, await Pages(sortDesc: false));
        Assert.Equal(Enumerable.Reverse(ascending), await Pages(sortDesc: true));
        Assert.Equal(Enumerable.Reverse(ascending), await Pages(sortDesc: null));

        // Different created_at, against the IDs' order: created_at decides, as before.
        for (var i = 0; i < ascending.Count; i++)
            await dialect.Execute("UPDATE {T}workflow_status SET created_at = @At WHERE workflow_uuid = @Id",
                [("At", 2000L - i), ("Id", ascending[i])]);
        Assert.Equal(Enumerable.Reverse(ascending), await Pages(sortDesc: false));
    }
}

// The rows a 0.2.4 executor wrote, captured by tools/capture-0.2.x-child-rows from the tag v0.2.4 (one file per dialect
// and cut point, embedded in this assembly), loaded into a test's database under fresh workflow IDs and the test's
// executor ID, so the launch under that ID recovers the parent.
file static class V024Rows
{
    public sealed record Ids(string ParentId, string ChildId);

    public static async Task<Ids> LoadAsync(ChildWorkflowDialect dialect, string cut, string executorId)
    {
        var name = $"ChildWorkflows/v0.2.4-{dialect.Name}-{cut}.json";
        await using var stream = typeof(V024Rows).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The capture {name} is not embedded.");
        using var capture = await JsonDocument.ParseAsync(stream);
        var root = capture.RootElement;
        Assert.Equal("v0.2.4", root.GetProperty("tag").GetString());
        Assert.Equal(dialect.Name, root.GetProperty("dialect").GetString());

        var oldParent = root.GetProperty("parentWorkflowId").GetString()!;
        var oldChild = root.GetProperty("childWorkflowId").GetString()!;
        var ids = new Ids($"v024-parent-{Guid.NewGuid():N}", Guid.NewGuid().ToString());
        var renamed = new Dictionary<string, string> { [oldParent] = ids.ParentId, [oldChild] = ids.ChildId };

        foreach (var table in new[] { "workflow_status", "operation_outputs" })
        {
            foreach (var row in root.GetProperty("tables").GetProperty(table).EnumerateArray())
            {
                var values = row.EnumerateObject().Select(column => (column.Name, Value: column.Name switch
                {
                    "workflow_uuid" or "child_workflow_id" or "parent_workflow_id" when column.Value.ValueKind == JsonValueKind.String
                        => renamed.GetValueOrDefault(column.Value.GetString()!, column.Value.GetString()!),
                    "executor_id" when column.Value.ValueKind == JsonValueKind.String => executorId,
                    _ => column.Value.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => (object?)column.Value.GetString(),
                        JsonValueKind.Number => column.Value.GetInt64(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => throw new InvalidOperationException($"Unexpected value in {name}: {column.Value}"),
                    },
                })).ToList();
                var sql = $"INSERT INTO {{T}}{table} ({string.Join(", ", values.Select(v => v.Name))}) VALUES ({string.Join(", ", values.Select((_, i) => $"@p{i}"))})";
                await dialect.Execute(sql, values.Select((v, i) => ($"p{i}", v.Value)).ToArray());
            }
        }
        return ids;
    }
}

// ── Dialects ──────────────────────────────────────────────────────────────────

// What a scenario needs of a dialect: its name, a builder, a system database it can give seams to, plain SQL on its
// tables ("{T}" stands for the schema's prefix) from a connection of its own, a probe that tells whether another
// writer holds a workflow row, and a fault that its retry takes.
internal sealed record ChildWorkflowDialect(
    string Name,
    Func<DbosBuilder> NewBuilder,
    Func<IDbosSerializer, SystemDatabase> NewDatabase,
    Func<string, (string Name, object? Value)[], Task> Execute,
    Func<string, (string Name, object? Value)[], Task<object?>> Scalar,
    Func<string, Task<bool>> RowIsLocked,
    Func<Exception> RetryableFault);

[Collection("Postgres")]
public sealed class PostgresDbosExecutorChildWorkflowTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_child_workflow_pg_test";
    private readonly PostgresFixture _fixture;
    private readonly ChildWorkflowDialect _dialect;

    public PostgresDbosExecutorChildWorkflowTests(PostgresFixture fixture)
    {
        _fixture = fixture;
        _dialect = new ChildWorkflowDialect(
            "postgres",
            () => Dbos.Builder("dbos-child-pg-test"),
            serializer => new PostgresSystemDatabase(_fixture.ConnectionString, Schema, serializer),
            async (sql, parameters) =>
            {
                await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = Command(connection, sql, parameters);
                await command.ExecuteNonQueryAsync();
            },
            async (sql, parameters) =>
            {
                await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = Command(connection, sql, parameters);
                var value = await command.ExecuteScalarAsync();
                return value is DBNull ? null : value;
            },
            RowIsLockedAsync,
            () => new PostgresException("the connection was lost after the commit", "ERROR", "ERROR", "08006"));
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql.Replace("{T}", $"\"{Schema}\".", StringComparison.Ordinal), connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    // NOWAIT: a row lock that another transaction holds (the lock a cancel's update needs) fails at once.
    private async Task<bool> RowIsLockedAsync(string workflowId)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var tx = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT 1 FROM \"{Schema}\".workflow_status WHERE workflow_uuid = @Id FOR NO KEY UPDATE NOWAIT", connection, tx);
        command.Parameters.AddWithValue("Id", workflowId);
        try
        {
            await command.ExecuteScalarAsync();
            await tx.RollbackAsync();
            return false;
        }
        catch (PostgresException ex) when (ex.SqlState == "55P03")
        {
            return true;
        }
    }

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema).RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact] public Task AStartInABodyIsRecordedInItsParent() => ChildWorkflowScenarios.AStartInABodyIsRecordedInItsParent(_dialect);
    [Fact] public Task AGivenChildIdIsUsedAndRecorded() => ChildWorkflowScenarios.AGivenChildIdIsUsedAndRecorded(_dialect);
    [Fact] public Task AnEnqueuedChildIsRecordedAndRunByItsQueue() => ChildWorkflowScenarios.AnEnqueuedChildIsRecordedAndRunByItsQueue(_dialect);
    [Fact] public Task AChildTakesItsParentsDeadlineUnlessItsCallSetsOne() => ChildWorkflowScenarios.AChildTakesItsParentsDeadlineUnlessItsCallSetsOne(_dialect);
    [Fact] public Task AReplayAfterARestartAttachesToTheRecordedChild() => ChildWorkflowScenarios.AReplayAfterARestartAttachesToTheRecordedChild(_dialect);
    [Fact] public Task AReplayAttachesToALiveChildWithoutTakingIt() => ChildWorkflowScenarios.AReplayAttachesToALiveChildWithoutTakingIt(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(_dialect);
    [Fact] public Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce() => ChildWorkflowScenarios.ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(_dialect);
    [Fact] public Task AStartOfAParentThatLostItsOwnershipWritesNothing() => ChildWorkflowScenarios.AStartOfAParentThatLostItsOwnershipWritesNothing(_dialect);
    [Fact] public Task TheFenceHoldsTheParentUntilTheStartCommits() => ChildWorkflowScenarios.TheFenceHoldsTheParentUntilTheStartCommits(_dialect);
    [Fact] public Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(_dialect);
    [Fact] public Task AReplayThatStartsAChildWhereAStepRanIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAChildWhereAStepRanIsRefused(_dialect);
    [Fact] public Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused() => ChildWorkflowScenarios.AReplayThatRunsAStepWhereAChildWasStartedIsRefused(_dialect);
    [Fact] public Task OverlappingStartsInSeparateFlowsTakeDistinctFunctionIds() => ChildWorkflowScenarios.OverlappingStartsInSeparateFlowsTakeDistinctFunctionIds(_dialect);
    [Fact] public Task AConflictingChildIdIsARecordedRefusal() => ChildWorkflowScenarios.AConflictingChildIdIsARecordedRefusal(_dialect);
    [Theory, InlineData("dead-lettered"), InlineData("deleted")] public Task ADeduplicationRefusalIsReplayedWithItsRecordedFieldsAfterItsHolderIsGone(string gone) => ChildWorkflowScenarios.ADeduplicationRefusalIsReplayedWithItsRecordedFieldsAfterItsHolderIsGone(_dialect, gone);
    [Fact] public Task TheDatabaseRefusesAChildStartWithoutTheParentsTokenOrForAnotherParent() => ChildWorkflowScenarios.TheDatabaseRefusesAChildStartWithoutTheParentsTokenOrForAnotherParent(_dialect);
    [Fact] public Task TheDatabaseKeepsAGivenDeadlineOverATimeout() => ChildWorkflowScenarios.TheDatabaseKeepsAGivenDeadlineOverATimeout(_dialect);
    [Fact] public Task AFoundChildIdWinsOverAnotherRowsDeduplicationId() => ChildWorkflowScenarios.AFoundChildIdWinsOverAnotherRowsDeduplicationId(_dialect);
    [Fact] public Task AChildsDeadlineStopsAtTheLastOneADateTimeOffsetHolds() => ChildWorkflowScenarios.AChildsDeadlineStopsAtTheLastOneADateTimeOffsetHolds(_dialect);
    [Fact] public Task AChildBodySeesOneContextWhetherStartedDirectlyQueuedOrRecovered() => ChildWorkflowScenarios.AChildBodySeesOneContextWhetherStartedDirectlyQueuedOrRecovered(_dialect);
    [Theory, InlineData("id"), InlineData("deduplication")] public Task AConflictingRowThatVanishesBeforeItIsReadIsTriedAgain(string by) => ChildWorkflowScenarios.AConflictingRowThatVanishesBeforeItIsReadIsTriedAgain(_dialect, by);
    [Fact] public Task ARowThatVanishesAtEveryInsertLeavesTheParentToItsRecovery() => ChildWorkflowScenarios.ARowThatVanishesAtEveryInsertLeavesTheParentToItsRecovery(_dialect);
    [Fact] public Task ARaceThatOutlastsOneTransactionIsTakenByTheDatabaseRetries() => ChildWorkflowScenarios.ARaceThatOutlastsOneTransactionIsTakenByTheDatabaseRetries(_dialect);
    [Theory, InlineData("async"), InlineData("blocking")] public Task AStepThatAwaitsAChildsLiveHandleLetsTheRaceOut(string stepBody) => ChildWorkflowScenarios.AStepThatAwaitsAChildsLiveHandleLetsTheRaceOut(_dialect, stepBody);
    [Fact] public Task ARowWithTheChildsIdThatAppearsAfterTheInsertIsAttachedNotRefused() => ChildWorkflowScenarios.ARowWithTheChildsIdThatAppearsAfterTheInsertIsAttachedNotRefused(_dialect);
    [Fact] public Task AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait() => ChildWorkflowScenarios.AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait(_dialect);
    [Fact] public Task AChildOfAnotherParentIsAttachedNotAdopted() => ChildWorkflowScenarios.AChildOfAnotherParentIsAttachedNotAdopted(_dialect);
    [Fact] public Task AStartFromAStepIsRefused() => ChildWorkflowScenarios.AStartFromAStepIsRefused(_dialect);
    [Fact] public Task AStartBesideAHeldStepIsAChildStart() => ChildWorkflowScenarios.AStartBesideAHeldStepIsAChildStart(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task AStartThroughAnotherInstanceInABodyIsNotAChild() => ChildWorkflowScenarios.AStartThroughAnotherInstanceInABodyIsNotAChild(_dialect);
    [Fact] public Task ARefusalIsRecordedInTheParentRowsFormat() => ChildWorkflowScenarios.ARefusalIsRecordedInTheParentRowsFormat(_dialect);
    [Fact] public Task A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A024ParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A024ParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Theory, InlineData("class"), InlineData("instance")] public Task AChildIdOfAnotherRegistrationIsARecordedRefusal(string differs) => ChildWorkflowScenarios.AChildIdOfAnotherRegistrationIsARecordedRefusal(_dialect, differs);
}

public sealed class SqliteDbosExecutorChildWorkflowTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);
    private readonly ChildWorkflowDialect _dialect;

    public SqliteDbosExecutorChildWorkflowTests()
    {
        _dialect = new ChildWorkflowDialect(
            "sqlite",
            () => Dbos.Builder("dbos-child-sqlite-test"),
            serializer => new SqliteSystemDatabase(_fixture.ConnectionString, serializer),
            async (sql, parameters) =>
            {
                await using var connection = new SqliteConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = Command(connection, sql, parameters);
                await command.ExecuteNonQueryAsync();
            },
            async (sql, parameters) =>
            {
                await using var connection = new SqliteConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = Command(connection, sql, parameters);
                var value = await command.ExecuteScalarAsync();
                return value is DBNull ? null : value;
            },
            RowIsLockedAsync,
            () => new SqliteException("the database was locked after the commit", 5));
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql.Replace("{T}", string.Empty, StringComparison.Ordinal);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
        return command;
    }

    // SQLite locks the database, not a row: another writer's BEGIN IMMEDIATE is refused while a write transaction is
    // open. Microsoft.Data.Sqlite retries a busy command until its timeout: 1 s here, the shortest it takes.
    private async Task<bool> RowIsLockedAsync(string workflowId)
    {
        _ = workflowId;
        await using var connection = new SqliteConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 1;
        command.CommandText = "BEGIN IMMEDIATE";
        try
        {
            await command.ExecuteNonQueryAsync();
            command.CommandText = "ROLLBACK";
            await command.ExecuteNonQueryAsync();
            return false;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
        {
            return true;
        }
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        await new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite).RunAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();
    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    [Fact] public Task AStartInABodyIsRecordedInItsParent() => ChildWorkflowScenarios.AStartInABodyIsRecordedInItsParent(_dialect);
    [Fact] public Task AGivenChildIdIsUsedAndRecorded() => ChildWorkflowScenarios.AGivenChildIdIsUsedAndRecorded(_dialect);
    [Fact] public Task AnEnqueuedChildIsRecordedAndRunByItsQueue() => ChildWorkflowScenarios.AnEnqueuedChildIsRecordedAndRunByItsQueue(_dialect);
    [Fact] public Task AChildTakesItsParentsDeadlineUnlessItsCallSetsOne() => ChildWorkflowScenarios.AChildTakesItsParentsDeadlineUnlessItsCallSetsOne(_dialect);
    [Fact] public Task AReplayAfterARestartAttachesToTheRecordedChild() => ChildWorkflowScenarios.AReplayAfterARestartAttachesToTheRecordedChild(_dialect);
    [Fact] public Task AReplayAttachesToALiveChildWithoutTakingIt() => ChildWorkflowScenarios.AReplayAttachesToALiveChildWithoutTakingIt(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(_dialect);
    [Fact] public Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce() => ChildWorkflowScenarios.ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(_dialect);
    [Fact] public Task AStartOfAParentThatLostItsOwnershipWritesNothing() => ChildWorkflowScenarios.AStartOfAParentThatLostItsOwnershipWritesNothing(_dialect);
    [Fact] public Task TheFenceHoldsTheParentUntilTheStartCommits() => ChildWorkflowScenarios.TheFenceHoldsTheParentUntilTheStartCommits(_dialect);
    [Fact] public Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(_dialect);
    [Fact] public Task AReplayThatStartsAChildWhereAStepRanIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAChildWhereAStepRanIsRefused(_dialect);
    [Fact] public Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused() => ChildWorkflowScenarios.AReplayThatRunsAStepWhereAChildWasStartedIsRefused(_dialect);
    [Fact] public Task OverlappingStartsInSeparateFlowsTakeDistinctFunctionIds() => ChildWorkflowScenarios.OverlappingStartsInSeparateFlowsTakeDistinctFunctionIds(_dialect);
    [Fact] public Task AConflictingChildIdIsARecordedRefusal() => ChildWorkflowScenarios.AConflictingChildIdIsARecordedRefusal(_dialect);
    [Theory, InlineData("dead-lettered"), InlineData("deleted")] public Task ADeduplicationRefusalIsReplayedWithItsRecordedFieldsAfterItsHolderIsGone(string gone) => ChildWorkflowScenarios.ADeduplicationRefusalIsReplayedWithItsRecordedFieldsAfterItsHolderIsGone(_dialect, gone);
    [Fact] public Task TheDatabaseRefusesAChildStartWithoutTheParentsTokenOrForAnotherParent() => ChildWorkflowScenarios.TheDatabaseRefusesAChildStartWithoutTheParentsTokenOrForAnotherParent(_dialect);
    [Fact] public Task TheDatabaseKeepsAGivenDeadlineOverATimeout() => ChildWorkflowScenarios.TheDatabaseKeepsAGivenDeadlineOverATimeout(_dialect);
    [Fact] public Task AFoundChildIdWinsOverAnotherRowsDeduplicationId() => ChildWorkflowScenarios.AFoundChildIdWinsOverAnotherRowsDeduplicationId(_dialect);
    [Fact] public Task AChildsDeadlineStopsAtTheLastOneADateTimeOffsetHolds() => ChildWorkflowScenarios.AChildsDeadlineStopsAtTheLastOneADateTimeOffsetHolds(_dialect);
    [Fact] public Task AChildBodySeesOneContextWhetherStartedDirectlyQueuedOrRecovered() => ChildWorkflowScenarios.AChildBodySeesOneContextWhetherStartedDirectlyQueuedOrRecovered(_dialect);
    [Fact] public Task AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait() => ChildWorkflowScenarios.AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait(_dialect);
    [Fact] public Task AChildOfAnotherParentIsAttachedNotAdopted() => ChildWorkflowScenarios.AChildOfAnotherParentIsAttachedNotAdopted(_dialect);
    [Fact] public Task AStartFromAStepIsRefused() => ChildWorkflowScenarios.AStartFromAStepIsRefused(_dialect);
    [Fact] public Task AStartBesideAHeldStepIsAChildStart() => ChildWorkflowScenarios.AStartBesideAHeldStepIsAChildStart(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task AStartThroughAnotherInstanceInABodyIsNotAChild() => ChildWorkflowScenarios.AStartThroughAnotherInstanceInABodyIsNotAChild(_dialect);
    [Fact] public Task ARefusalIsRecordedInTheParentRowsFormat() => ChildWorkflowScenarios.ARefusalIsRecordedInTheParentRowsFormat(_dialect);
    [Fact] public Task A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A024ParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A024ParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Theory, InlineData("class"), InlineData("instance")] public Task AChildIdOfAnotherRegistrationIsARecordedRefusal(string differs) => ChildWorkflowScenarios.AChildIdOfAnotherRegistrationIsARecordedRefusal(_dialect, differs);
}
