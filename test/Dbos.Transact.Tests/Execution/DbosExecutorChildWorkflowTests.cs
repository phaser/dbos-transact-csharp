using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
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
    public const string TokenChild = "token-child";
    public const string AtOnceChild = "at-once-child";
    public const string Parent = "parent";

    // Fixed class names, so the rows that a 0.2.4 executor wrote (Fixtures/ChildWorkflows) name these registrations.
    public const string ChildClass = "child-test-children";
    public const string ParentClass = "child-test-parent";

    // A class that also has a workflow named "child", and a second instance of ChildClass.
    public const string OtherClass = "child-test-other-class";
    public const string SecondInstance = "second";

    // What a recorded wait's operation is named (issue #109), as in the other DBOS libraries.
    public const string GetResult = "DBOS.getResult";

    // The class of WaitNamedHost, whose workflows are named GetResult and GetResultOtherCase.
    public const string WaitNamedClass = "child-test-wait-named";

    // The wait's name in another casing: another name.
    public const string GetResultOtherCase = "DBOS.GetResult";

    // The workflows of ShapeHost, one per return shape of a proxy call.
    public const string ShapeClass = "child-test-shapes";
    public const string ShapeTaskOfT = "shape-task-of-t";
    public const string ShapeValueTaskOfT = "shape-value-task-of-t";
    public const string ShapeVoid = "shape-void";
    public const string ShapeTask = "shape-task";
    public const string ShapeValueTask = "shape-value-task";
    public const string ShapePortable = "shape-portable";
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

    Task<string> TokenChildAsync(int n, CancellationToken ct);

    Task<int> AtOnceChildAsync(int n);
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

    // Throws before it returns its task (not async): the start records the reflection wrapper as its error, as on main.
    [Workflow(Name = ChildNames.AtOnceChild)]
    public Task<int> AtOnceChildAsync(int n) => throw new InvalidOperationException($"the child refuses {n} at once");

    // Ten times its input, and whether the token that its body got can be cancelled ("False" for CancellationToken.None).
    [Workflow(Name = ChildNames.TokenChild)]
    public async Task<string> TokenChildAsync(int n, CancellationToken ct)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return $"{n * 10} {ct.CanBeCanceled}";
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

// A value that a portable workflow returns: a proxy call gives it back decoded and coerced to the declared type.
file sealed record ShapeValue(int Number, string Text);

file interface IShapeHost
{
    Task<int> TaskOfTAsync(int n);

    ValueTask<int> ValueTaskOfTAsync(int n);

    void Void(int n);

    Task TaskAsync(int n);

    ValueTask ValueTaskAsync(int n);

    Task<ShapeValue> PortableAsync(int n);
}

// One workflow per return shape that a proxy call supports (issue #109): T of Task<T> and ValueTask<T>, nothing for
// void, Task and ValueTask.
[WorkflowClassName(ChildNames.ShapeClass)]
file sealed class ShapeHost(ChildCounters counters) : IShapeHost
{
    [Workflow(Name = ChildNames.ShapeTaskOfT)]
    public async Task<int> TaskOfTAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return n * 10;
    }

    [Workflow(Name = ChildNames.ShapeValueTaskOfT)]
    public async ValueTask<int> ValueTaskOfTAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return n * 10;
    }

    [Workflow(Name = ChildNames.ShapeVoid)]
    public void Void(int n) => counters.EnterAsync(DbosContext.GetWorkflowId()!).GetAwaiter().GetResult();

    [Workflow(Name = ChildNames.ShapeTask)]
    public async Task TaskAsync(int n) => await counters.EnterAsync(DbosContext.GetWorkflowId()!);

    [Workflow(Name = ChildNames.ShapeValueTask)]
    public async ValueTask ValueTaskAsync(int n) => await counters.EnterAsync(DbosContext.GetWorkflowId()!);

    [Workflow(Name = ChildNames.ShapePortable, SerializationStrategy = SerializationStrategy.Portable)]
    public async Task<ShapeValue> PortableAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return new ShapeValue(n, $"value {n}");
    }
}

file interface IWaitNamedHost
{
    Task<int> NamedLikeTheWaitAsync(int n);

    Task<int> NamedLikeTheWaitInAnotherCaseAsync(int n);
}

// A workflow named like a recorded wait: a child start of it is refused; it runs as before as a top-level workflow.
[WorkflowClassName(ChildNames.WaitNamedClass)]
file sealed class WaitNamedHost(ChildCounters counters) : IWaitNamedHost
{
    [Workflow(Name = ChildNames.GetResult)]
    public async Task<int> NamedLikeTheWaitAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return n * 10;
    }

    [Workflow(Name = ChildNames.GetResultOtherCase)]
    public async Task<int> NamedLikeTheWaitInAnotherCaseAsync(int n)
    {
        await counters.EnterAsync(DbosContext.GetWorkflowId()!);
        return n * 10;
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

    // A step named like a recorded wait: a step as any other (no awaited ID).
    [Step(Name = ChildNames.GetResult)]
    Task<int> NamedLikeTheWaitAsync(int value);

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

    // A step that awaits a workflow's result twice, through a retrieved handle and by its ID: not recorded (#109).
    [Step]
    Task<int> AwaitInAStepAsync(string workflowId);

    // A step whose body calls a [Workflow] method through the proxy: refused (#109, D1).
    [Step]
    Task<int> CallTheChildThroughTheProxyAsync(int value);

    // A step whose body calls a [Workflow] method through another DBOS instance's proxy (ParentContext.OtherChildren).
    [Step]
    Task<int> CallAnotherInstancesChildAsync(int value);
}

file sealed class ParentContext
{
    public Dbos Dbos { get; set; } = null!;
    public IChildTestSteps Steps { get; set; } = null!;
    public IChildHost Children { get; set; } = null!;
    public IShapeHost Shapes { get; set; } = null!;
    public IWaitNamedHost WaitNamed { get; set; } = null!;
    public IChildHost? OtherChildren { get; set; }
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

    public Task<int> NamedLikeTheWaitAsync(int value) => Task.FromResult(value + 100);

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

    public async Task<int> AwaitInAStepAsync(string workflowId) =>
        await context.Dbos.RetrieveWorkflow<int>(workflowId).GetResultAsync() + await context.Dbos.GetResultAsync<int>(workflowId);

    public Task<int> CallTheChildThroughTheProxyAsync(int value) => context.Children.ChildAsync(value);

    public Task<int> CallAnotherInstancesChildAsync(int value) =>
        (context.OtherChildren ?? throw new InvalidOperationException("No other instance's proxy is set.")).ChildAsync(value);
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
    private static Task<ChildProcess> LaunchAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        IDbosSerializer? serializer,
        Action<SystemDatabase>? configure = null,
        params Queue[] queues) =>
        LaunchCoreAsync(dialect, executorId, counters, parentBody, serializer, dialect.NewDatabase, configure, queues);

    // The same, on a system database that logs each data statement it sends in `log` (DC-13).
    private static Task<ChildProcess> LaunchCountedAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        StatementLog log,
        Action<SystemDatabase>? configure = null) =>
        LaunchCoreAsync(dialect, executorId, counters, parentBody, serializer: null, s => dialect.NewCountingDatabase(s, log), configure);

    private static async Task<ChildProcess> LaunchCoreAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        IDbosSerializer? serializer,
        Func<IDbosSerializer, SystemDatabase> newDatabase,
        Action<SystemDatabase>? configure = null,
        params Queue[] queues)
    {
        var dbos = dialect.NewBuilder()
            .WithOptions(o => o with { ExecutorId = executorId, Migrate = false, Serializer = serializer ?? o.Serializer })
            .UseSystemDatabase(serializer =>
            {
                var database = newDatabase(serializer);
                configure?.Invoke(database);
                return database;
            })
            .Build();
        var context = new ParentContext { Dbos = dbos };
        var steps = new ChildTestSteps(context);
        context.Steps = dbos.RegisterProxy<IChildTestSteps>(steps);
        context.Children = dbos.RegisterProxy<IChildHost>(new ChildHost(counters));
        context.Shapes = dbos.RegisterProxy<IShapeHost>(new ShapeHost(counters));
        context.WaitNamed = dbos.RegisterProxy<IWaitNamedHost>(new WaitNamedHost(counters));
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
        Action<SystemDatabase>? configure = null,
        StartWorkflowOptions? options = null,
        Func<Dbos, string, Task>? beforeStop = null)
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
        var parent = await StartParent(stopping.Dbos, options: options);
        await reached.Task.WaitAsync(Wait);
        var status = await stopping.Dbos.GetWorkflowStatusAsync(parent.WorkflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        if (beforeStop is not null)
            await beforeStop(stopping.Dbos, parent.WorkflowId);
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

    // A workflow's operations other than its recorded waits (issue #109): what the tests of the start look at. The tests
    // of the recorded wait list every operation, and so does an assertion that a parent recorded nothing.
    private static async Task<List<StepInfo>> StartsAndStepsOf(Dbos dbos, string workflowId) =>
        (await dbos.ListWorkflowStepsAsync(workflowId)).Where(s => !RecordedWait.IsWait(s.FunctionName, s.ChildWorkflowId)).ToList();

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
        var steps = await StartsAndStepsOf(process.Dbos, parent.WorkflowId);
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        Assert.Single(await StartsAndStepsOf(restarted.Dbos, parentId));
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
        Assert.Single(await StartsAndStepsOf(restarted.Dbos, parentId));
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
        Assert.Single(await StartsAndStepsOf(restarted.Dbos, parentId));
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
        Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        Assert.Equal(childId, Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId)).ChildWorkflowId);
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
        Assert.Equal(ids, (await StartsAndStepsOf(restarted.Dbos, parentId)).Select(s => s.ChildWorkflowId));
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
        var steps = await StartsAndStepsOf(process.Dbos, parent.WorkflowId);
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
        var step = Assert.Single(await StartsAndStepsOf(restarted.Dbos, parentId));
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        var step = Assert.Single(await StartsAndStepsOf(restarted.Dbos, parentId));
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
            var start = Assert.Single(await StartsAndStepsOf(racing.Dbos, outerId)); // no checkpoint at the step
            Assert.Equal((0, $"{outerId}-0"), (start.FunctionId, start.ChildWorkflowId));
        }
        Assert.Equal(WorkflowDao.ChildInsertAttempts * SystemDatabase.MaxRetries, attempts.Count);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal($"{takenId}=20", await restarted.Dbos.GetResultAsync<string>(outerId).WaitAsync(Wait));
        Assert.Equal($"{takenId}=20", await restarted.Dbos.GetResultAsync<string>($"{outerId}-0").WaitAsync(Wait));
        var steps = await StartsAndStepsOf(restarted.Dbos, outerId);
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        var steps = await StartsAndStepsOf(process.Dbos, parent.WorkflowId);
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
        Assert.Equal(sharedId, Assert.Single(await StartsAndStepsOf(process.Dbos, second.WorkflowId)).ChildWorkflowId);
        Assert.Equal(1, counters.Entries(sharedId));
    }

    // ── The owner's refusals (issue #109) ─────────────────────────────────────

    // A body that waits for its own result, by its ID or through a retrieved handle, is refused at once with
    // InvalidOperationException: its end comes only after the wait. No function ID is taken and nothing is recorded, so
    // the next step takes the ID the wait would have taken. Before, the wait polled until the parent's deadline, or for
    // ever without one.
    public static async Task AWaitOfABodyForItsOwnResultIsRefused(ChildWorkflowDialect dialect, string how)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var before = await c.Steps.AddOneAsync(n);
            var self = DbosContext.GetWorkflowId()!;
            Func<Task> wait = how switch
            {
                "by-id" => () => c.Dbos.GetResultAsync<string>(self),
                _ => () => c.Dbos.RetrieveWorkflow<string>(self).GetResultAsync(),
            };
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(wait);
            await c.Steps.AddOneAsync(before);
            return refused.Message;
        });

        var parent = await StartParent(process.Dbos, 1);
        var message = await parent.GetResultAsync().WaitAsync(Wait);

        Assert.Equal(
            $"Workflow {parent.WorkflowId} cannot wait for its own result: its end comes only after this wait.", message);
        Assert.Equal([(0, nameof(IChildTestSteps.AddOneAsync), (string?)null), (1, nameof(IChildTestSteps.AddOneAsync), null)],
            await OperationsOf(process.Dbos, parent.WorkflowId));
        Assert.Equal(WorkflowState.Success, (await process.Dbos.GetWorkflowStatusAsync(parent.WorkflowId))!.Status);
    }

    // The replay of a body that was refused a self-wait meets the same refusal, again taking no function ID: the steps
    // around it replay from their checkpoints at the same IDs.
    public static async Task ASelfWaitIsRefusedAgainOnTheReplay(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var executorId = NewExecutorId();
        static async Task<(int After, string Message)> UpToTheHold(ParentContext c, int n)
        {
            var before = await c.Steps.AddOneAsync(n);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(
                () => c.Dbos.GetResultAsync<string>(DbosContext.GetWorkflowId()!));
            return (await c.Steps.AddOneAsync(before), refused.Message);
        }
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, (c, n) => UpToTheHold(c, n));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var (after, message) = await UpToTheHold(c, n);
            return $"{after} {message}";
        });

        Assert.Equal(
            $"3 Workflow {parentId} cannot wait for its own result: its end comes only after this wait.",
            await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal([(0, nameof(IChildTestSteps.AddOneAsync), (string?)null), (1, nameof(IChildTestSteps.AddOneAsync), null)],
            await OperationsOf(restarted.Dbos, parentId));
    }

    // A child start of a workflow named exactly like a recorded wait (DBOS.getResult) is refused with
    // InvalidOperationException before any function ID is taken (also the proxy call's two): a start recorded under that
    // name would read as a wait on its replay. No child row is written and no body runs; the next step takes the ID the
    // start would have taken.
    public static async Task AChildStartOfAWorkflowNamedLikeAWaitIsRefused(ChildWorkflowDialect dialect, string how)
    {
        var counters = new ChildCounters();
        var queue = new Queue(NewId("wait-named-queue"));
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var before = await c.Steps.AddOneAsync(n);
            Func<Task> start = how switch
            {
                "start" => () => c.Dbos.StartWorkflowAsync<int>(ChildNames.GetResult, ChildNames.WaitNamedClass, null, [n]),
                "queued" => () => c.Dbos.StartWorkflowAsync<int>(
                    ChildNames.GetResult, ChildNames.WaitNamedClass, null, [n], new StartWorkflowOptions { QueueName = queue.Name }),
                _ => () => c.WaitNamed.NamedLikeTheWaitAsync(n),
            };
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(start);
            await c.Steps.AddOneAsync(before);
            return refused.Message;
        }, configure: null, queue);

        var parent = await StartParent(process.Dbos, 1);
        var message = await parent.GetResultAsync().WaitAsync(Wait);

        Assert.Equal(RefusedName(parent.WorkflowId), message);
        Assert.Equal([(0, nameof(IChildTestSteps.AddOneAsync), (string?)null), (1, nameof(IChildTestSteps.AddOneAsync), null)],
            await OperationsOf(process.Dbos, parent.WorkflowId));
        Assert.Equal(0, counters.Total);
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE name = @N", ("N", ChildNames.GetResult)));
    }

    private static string RefusedName(string parentId) =>
        $"Workflow '{ChildNames.GetResult}' cannot be started as a child of workflow {parentId}: the name is reserved for " +
        "the record of a wait. Start it outside a workflow body, or rename it.";

    // The replay of a body that was refused such a start meets the same refusal, again taking no function ID.
    public static async Task AChildNamedLikeAWaitIsRefusedAgainOnTheReplay(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var executorId = NewExecutorId();
        static async Task<(int After, string Message)> UpToTheHold(ParentContext c, int n)
        {
            var before = await c.Steps.AddOneAsync(n);
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => c.WaitNamed.NamedLikeTheWaitAsync(n));
            return (await c.Steps.AddOneAsync(before), refused.Message);
        }
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, (c, n) => UpToTheHold(c, n));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var (after, message) = await UpToTheHold(c, n);
            return $"{after} {message}";
        });

        Assert.Equal($"3 {RefusedName(parentId)}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal([(0, nameof(IChildTestSteps.AddOneAsync), (string?)null), (1, nameof(IChildTestSteps.AddOneAsync), null)],
            await OperationsOf(restarted.Dbos, parentId));
        Assert.Equal(0, counters.Total);
    }

    // The refusal is a child start's only: a top-level workflow of that name starts and runs as before, directly and
    // through a queue; and in a body, a step of that name is a step as any other.
    public static async Task AWorkflowOrAStepNamedLikeAWaitRunsAsBeforeOutsideAChildStart(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var queue = new Queue(NewId("wait-named-queue"));
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var first = await c.Steps.NamedLikeTheWaitAsync(n);
            var again = await c.Steps.AddOneAsync(first);
            return $"{first} {again}";
        }, configure: null, queue);

        var direct = await process.Dbos.StartWorkflowAsync<int>(ChildNames.GetResult, ChildNames.WaitNamedClass, null, [2]);
        var queued = await process.Dbos.StartWorkflowAsync<int>(
            ChildNames.GetResult, ChildNames.WaitNamedClass, null, [3], new StartWorkflowOptions { QueueName = queue.Name });
        var parent = await StartParent(process.Dbos, 1);

        Assert.Equal(20, await direct.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(30, await queued.GetResultAsync().WaitAsync(Wait));
        Assert.Equal("101 102", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([(0, ChildNames.GetResult, (string?)null), (1, nameof(IChildTestSteps.AddOneAsync), null)],
            await OperationsOf(process.Dbos, parent.WorkflowId));
        Assert.Equal(2, counters.Total);
    }

    // The reserved name is exact (ordinal): a child named like the wait in another casing starts, runs and is waited for
    // as any other child, through an explicit start and a proxy call.
    public static async Task AChildNamedLikeAWaitInAnotherCaseIsAnyChild(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var started = await c.Dbos.StartWorkflowAsync<int>(ChildNames.GetResultOtherCase, ChildNames.WaitNamedClass, null, [n]);
            var first = await started.GetResultAsync();
            var second = await c.WaitNamed.NamedLikeTheWaitInAnotherCaseAsync(n + 1);
            return $"{first} {second}";
        });

        var parent = await StartParent(process.Dbos, 1);

        Assert.Equal("10 20", await parent.GetResultAsync().WaitAsync(Wait));
        var p = parent.WorkflowId;
        Assert.Equal(
            [(0, ChildNames.GetResultOtherCase, $"{p}-0"), Waited(1, $"{p}-0"), (2, ChildNames.GetResultOtherCase, $"{p}-2"), Waited(3, $"{p}-2")],
            await OperationsOf(process.Dbos, p));
        Assert.Equal(2, counters.Total);
    }

    // The database's entry refuses a child row named like a recorded wait (ArgumentException on initStatus) before any
    // statement, also under the parent's valid token: nothing is written.
    public static async Task TheDatabaseRefusesAChildStartNamedLikeAWait(ChildWorkflowDialect dialect)
    {
        var parentId = NewId("parent");
        var childId = NewId("child");
        await dialect.Execute(
            "INSERT INTO {T}workflow_status (workflow_uuid, status, name, class_name, owner_xid, created_at, updated_at) " +
            "VALUES (@Id, 'PENDING', @Name, @Class, 'parent-token', 1, 1)",
            [("Id", parentId), ("Name", ChildNames.Parent), ("Class", ChildNames.ParentClass)]);
        var serializer = DbosJsonSerializer.Instance;
        var child = new WorkflowStatusInternal(
            childId, ChildNames.GetResult, ChildNames.WaitNamedClass, InstanceName: null, QueueName: null, DeduplicationId: null,
            Priority: null, QueuePartitionKey: null, Delay: null, AuthenticatedUser: null, AssumedRole: null,
            AuthenticatedRoles: null, Inputs: null, ExecutorId: "test", AppVersion: null, AppId: null, Timeout: null,
            Deadline: null, ParentWorkflowId: parentId, Serialization: serializer.Name);
        await using var database = dialect.NewDatabase(serializer);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => database.StartChildWorkflowAsync(
            child, new ChildStartParent(parentId, 0, "parent-token", serializer), "child-token"));

        Assert.Equal("initStatus", refused.ParamName);
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}workflow_status WHERE workflow_uuid = @Id", ("Id", childId)));
        Assert.Equal(0, await CountAsync(dialect, "SELECT COUNT(*) FROM {T}operation_outputs WHERE workflow_uuid = @Id", ("Id", parentId)));
    }

    // The stored form of a recorded wait (settled with the owner's choice), in the database: the row at the wait's ID
    // is named DBOS.getResult, its child_workflow_id is the awaited workflow, and its output, error and serialization
    // are the awaited row's own, as stored, for a value and for an error.
    public static async Task AWaitsRecordStoresTheAwaitedRowsEndAsStored(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var value = await c.Children.ChildAsync(n);
            await Assert.ThrowsAnyAsync<Exception>(() => c.Children.ChildAsync(-n));
            return $"{value}";
        });

        var parent = await StartParent(process.Dbos, 1);
        Assert.Equal("10", await parent.GetResultAsync().WaitAsync(Wait));

        async Task<string?> Column(string table, string key, string column, int? functionId = null) =>
            (string?)await dialect.Scalar(
                $"SELECT COALESCE({column}, '<null>') FROM {{T}}{table} WHERE workflow_uuid = @Id" +
                (functionId is null ? "" : " AND function_id = @F"),
                functionId is null ? [("Id", key)] : [("Id", key), ("F", functionId)]);
        foreach (var (functionId, childId, kind) in new[] { (1, $"{parent.WorkflowId}-0", "output"), (3, $"{parent.WorkflowId}-2", "error") })
        {
            Assert.Equal(ChildNames.GetResult, await Column("operation_outputs", parent.WorkflowId, "function_name", functionId));
            Assert.Equal(childId, await Column("operation_outputs", parent.WorkflowId, "child_workflow_id", functionId));
            foreach (var column in new[] { "output", "error", "serialization" })
                Assert.Equal(await Column("workflow_status", childId, column), await Column("operation_outputs", parent.WorkflowId, column, functionId));
            Assert.NotEqual("<null>", await Column("operation_outputs", parent.WorkflowId, kind, functionId));
            Assert.NotEqual("<null>", await Column("operation_outputs", parent.WorkflowId, "serialization", functionId));
        }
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
        var steps = await StartsAndStepsOf(process.Dbos, parent.WorkflowId);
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
        var steps = await StartsAndStepsOf(process.Dbos, parent.WorkflowId);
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
        var step = Assert.Single(await StartsAndStepsOf(process.Dbos, parent.WorkflowId));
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
        Assert.Single(await StartsAndStepsOf(process.Dbos, ids.ParentId));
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

    // ── Child workflows, part 2: the recorded wait (issue #109) ──────────────

    // A wait in a body on a handle that this instance issued takes the body's next function ID and records there the
    // awaited workflow's end, as DBOS.getResult with the awaited ID; its replay returns that end. These tests pin the
    // outcomes only: the bytes of the record wait for the owner's choice of its encoding. A clock that a test moves
    // (ManualClock) drives the waits' polls where a test needs them; a deadline is an hour away in real time, so only
    // that clock reaches it.

    private static readonly TimeSpan Poll = SystemDatabase.AwaitPollInterval;

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static DateTimeOffset AnHourAway() =>
        DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds());

    private static (int, string?, string?) Started(int functionId, string childId, string name = ChildNames.Child) =>
        (functionId, name, childId);

    private static (int, string?, string?) Waited(int functionId, string workflowId) =>
        (functionId, ChildNames.GetResult, workflowId);

    private static (int, string?, string?) Step(int functionId, string name) => (functionId, name, null);

    private static async Task<List<(int, string?, string?)>> OperationsOf(Dbos dbos, string workflowId) =>
        (await dbos.ListWorkflowStepsAsync(workflowId)).Select(s => (s.FunctionId, s.FunctionName, s.ChildWorkflowId)).ToList();

    private static string WorkflowIdOf(Exception ex) => ex switch
    {
        DbosWorkflowCancelledException e => e.WorkflowId,
        DbosWorkflowOwnershipLostException e => e.WorkflowId,
        _ => throw new InvalidOperationException($"no workflow ID in {ex.GetType().Name}", ex),
    };

    // Another execution takes the workflow's row (its owner token changes), as a recovery's claim would.
    private static Task TakeTheTokenAsync(ChildWorkflowDialect dialect, string workflowId) =>
        dialect.Execute("UPDATE {T}workflow_status SET owner_xid = 'a-later-execution' WHERE workflow_uuid = @Id", [("Id", workflowId)]);

    // Gives the row `workflowId` the end of the ended row `fromId`: its status, output, error and serialization
    // (fixture SQL: a resume, the one public way to change an end, takes only a CANCELLED workflow).
    private static Task CopyEndAsync(ChildWorkflowDialect dialect, string workflowId, string fromId) =>
        dialect.Execute(
            "UPDATE {T}workflow_status SET " +
            "status = (SELECT f.status FROM {T}workflow_status f WHERE f.workflow_uuid = @From), " +
            "output = (SELECT f.output FROM {T}workflow_status f WHERE f.workflow_uuid = @From), " +
            "error = (SELECT f.error FROM {T}workflow_status f WHERE f.workflow_uuid = @From), " +
            "serialization = (SELECT f.serialization FROM {T}workflow_status f WHERE f.workflow_uuid = @From) " +
            "WHERE workflow_uuid = @Id",
            [("Id", workflowId), ("From", fromId)]);

    // Writes over the end of the row `workflowId` the end of a child run with input `n` outside any body.
    private static async Task RewriteEndAsync(ChildWorkflowDialect dialect, string workflowId, int n)
    {
        await using var other = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), (_, _) => Task.FromResult("unused"));
        var source = await StartChild(other.Dbos, n);
        await source.GetResultAsync().WaitAsync(Wait);
        await CopyEndAsync(dialect, workflowId, source.WorkflowId);
    }

    // Moves the clock by the poll interval each time a wait armed its delay, until `task` ends.
    private static async Task DriveAsync(ManualClock clock, Task task)
    {
        while (!task.IsCompleted)
        {
            await Task.WhenAny(task, clock.WhenArmedAsync()).WaitAsync(Wait);
            if (!task.IsCompleted)
                clock.Advance(Poll);
        }
    }

    // The seams of PR 1's D108-22 race: once `armed` is set, every insert of the child `takenId` meets a row with its
    // ID that is gone at the read after it, past the database retries.
    private static void RaceTheInnerStart(
        ChildWorkflowDialect dialect, SystemDatabase db, string takenId, TaskCompletionSource armed, ConcurrentQueue<int> attempts)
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
    }

    // ── R: the recorded end is replayed ───────────────────────────────────────

    // R1: a replay returns the recorded end after the child's row was rewritten with another end, or deleted; the child
    // body ran once.
    public static async Task AReplayReturnsTheRecordedEndAfterTheChildsRowChanged(ChildWorkflowDialect dialect, string change)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        static async Task<string> StartAndWait(ParentContext c, int n)
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }
        var first = Signal<string>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await StartAndWait(c, n)));
        var childId = $"{parentId}-0";
        Assert.Equal($"{childId}=10", await first.Task);

        if (change == "rewritten")
            await RewriteEndAsync(dialect, childId, 9);
        else
            await DeleteRowAsync(dialect, childId);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, StartAndWait);

        Assert.Equal($"{childId}=10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries(childId));
        Assert.Equal([Started(0, childId), Waited(1, childId)], await OperationsOf(restarted.Dbos, parentId));
    }

    // R2: a child cancelled while its body is held: the wait reads the child's row, not its task, so it ends with the
    // CANCELLED end (DbosAwaitedWorkflowCancelledException naming the child) and records it. The child is then resumed
    // and ends with a value; the parent's replay still gives the recorded cancel.
    public static async Task ACancelledChildsEndIsRecordedAndReplayedAfterItsResume(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var hold = Signal();
        var counters = new ChildCounters { Hold = hold };
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var started = Signal<string>();
        var firstLive = Signal<Task<int>>();
        async Task<string> StartAndWait(ParentContext c, int n)
        {
            var child = await StartChild(c.Dbos, n);
            started.TrySetResult(child.WorkflowId);
            if (child is WorkflowHandleTcs<int> running)
                firstLive.TrySetResult(running.Live); // the first run's child, which runs in this process
            try
            {
                return $"{child.WorkflowId}={await child.GetResultAsync()}";
            }
            catch (DbosAwaitedWorkflowCancelledException ex)
            {
                return $"{ex.WorkflowId} cancelled";
            }
        }
        await using var admin = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"));
        var first = Signal<string>();
        var stopping = RunUntilHeldAndStopAsync(
            dialect, executorId, counters, async (c, n) => first.TrySetResult(await StartAndWait(c, n)), db => db.Clock = clock);
        var childId = await started.Task.WaitAsync(Wait);
        await counters.Entered(childId).WaitAsync(Wait);

        await admin.Dbos.CancelWorkflowAsync(childId);
        // Driven until the first run has stopped: a fault of the wait (a poll's or its insert's) ends the drive, and the
        // stop rethrows it here.
        await DriveAsync(clock, stopping);
        var parentId = await stopping;
        Assert.Equal($"{childId} cancelled", await first.Task);

        counters.Hold = null;
        hold.TrySetResult();
        // The released child body ends in its stopped instance: joined, whatever its end, so none of its final writes
        // meets the resume or the restart.
        var released = await firstLive.Task.WaitAsync(Wait);
        await Task.WhenAny(released).WaitAsync(Wait);
        // Stopped before the resume and the restart: the resume returns the child to the internal queue (#125), as the
        // launch recovery returns the parent, and every live instance polls it; the admin instance (same workflows, same
        // version) would run the child, or its own parent body. A client, which runs nothing, resumes the child; the
        // restarted instance runs both.
        await admin.DisposeAsync();
        await using (var client = new DbosClient(dialect.NewDatabase(DbosJsonSerializer.Instance), ownsSystemDatabase: true))
            await client.ResumeWorkflowAsync<int>(childId);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, StartAndWait);

        Assert.Equal(10, await restarted.Dbos.GetResultAsync<int>(childId).WaitAsync(Wait));
        Assert.Equal($"{childId} cancelled", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal([Started(0, childId), Waited(1, childId)], await OperationsOf(restarted.Dbos, parentId));
    }

    // R3 (D109-3, D109-10): an ERROR end (the child's own failure), a dead-lettered end and an ERROR row without a
    // payload (rows that a start with the given ID attaches to, as in PR 1) end the wait as a direct wait outside a
    // body ends: the same type and message. The end is recorded and replayed after the row was rewritten with a value.
    public static async Task AFailedChildsEndIsRecordedAndReplayed(ChildWorkflowDialect dialect, string end)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var givenId = NewId("given");
        if (end != "error")
        {
            await InsertRowAsync(dialect, givenId, name: ChildNames.Child);
            await dialect.Execute(
                "UPDATE {T}workflow_status SET status = @Status, output = NULL, error = NULL WHERE workflow_uuid = @Id",
                [("Id", givenId), ("Status", end == "dead-lettered" ? "MAX_RECOVERY_ATTEMPTS_EXCEEDED" : "ERROR")]);
        }
        static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";
        async Task<string> StartAndWait(ParentContext c, int n)
        {
            var child = end == "error" ? await StartChild(c.Dbos, -n) : await StartChild(c.Dbos, n, new StartWorkflowOptions(givenId));
            try
            {
                return $"{child.WorkflowId}={await child.GetResultAsync()}";
            }
            catch (Exception ex)
            {
                return $"{child.WorkflowId} {Describe(ex)}";
            }
        }
        var first = Signal<string>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await StartAndWait(c, n)));
        var childId = end == "error" ? $"{parentId}-0" : givenId;

        string direct;
        await using (var other = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused")))
            direct = Describe(await Assert.ThrowsAnyAsync<Exception>(() => other.Dbos.RetrieveWorkflow<int>(childId).GetResultAsync().WaitAsync(Wait)));
        Assert.Equal($"{childId} {direct}", await first.Task);
        Assert.StartsWith(
            end == "dead-lettered" ? $"{nameof(DbosMaxRecoveryAttemptsExceededException)}: " : $"{nameof(InvalidOperationException)}: ",
            direct, StringComparison.Ordinal);

        await RewriteEndAsync(dialect, childId, 9);
        await using var restarted = await LaunchAsync(dialect, executorId, counters, StartAndWait);

        Assert.Equal($"{childId} {direct}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal([Started(0, childId), Waited(1, childId)], await OperationsOf(restarted.Dbos, parentId));
    }

    // R4 (D110-4): an awaited row stored without a serialization name, as rows were before the name existed, native or
    // portable, a value or an error: a wait in a body reads it with the configured serializer, and its replay after a
    // restart with the other serializer configured, the row gone, gives the same end. Only the outcome is pinned, not
    // the record's stored form.
    public static async Task ALegacyRowsEndReadsTheSameAfterTheSerializerChanges(ChildWorkflowDialect dialect, string serializer, string end)
    {
        IDbosSerializer? before = serializer == "portable" ? DbosPortableSerializer.Instance : null;
        IDbosSerializer? after = serializer == "portable" ? null : DbosPortableSerializer.Instance;
        var counters = new ChildCounters();
        string awaitedId;
        await using (var writer = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"), before))
        {
            var awaited = await writer.Dbos.StartWorkflowAsync<int>(ChildNames.Child, ChildNames.ChildClass, null, [end == "value" ? 7 : -7]);
            awaitedId = awaited.WorkflowId;
            Assert.Equal(end == "error", await Record.ExceptionAsync(() => awaited.GetResultAsync().WaitAsync(Wait)) is not null);
        }
        Assert.Equal(serializer == "portable" ? DbosPortableSerializer.SerializerName : DbosJsonSerializer.Instance.Name,
            await dialect.Scalar("SELECT serialization FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", awaitedId)]));
        await dialect.Execute("UPDATE {T}workflow_status SET serialization = NULL WHERE workflow_uuid = @Id", [("Id", awaitedId)]);

        static async Task<string> ReadEndAsync(Dbos dbos, string workflowId)
        {
            try
            {
                return $"value {await dbos.GetResultAsync<int>(workflowId)}";
            }
            catch (Exception ex) when (ex is not DbosWorkflowCancelledException and not DbosWorkflowOwnershipLostException)
            {
                return $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        var executorId = NewExecutorId();
        var seen = Signal<string>();
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        string parentId;
        await using (var waiting = await LaunchAsync(dialect, executorId, counters, async (c, _) =>
        {
            seen.TrySetResult(await ReadEndAsync(c.Dbos, awaitedId));
            return await never.Task;
        }, before))
        {
            parentId = (await StartParent(waiting.Dbos)).WorkflowId;
            await seen.Task.WaitAsync(Wait);
        }
        await DeleteRowAsync(dialect, awaitedId);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, (c, _) => ReadEndAsync(c.Dbos, awaitedId), after);

        Assert.Equal(await seen.Task, await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        if (end == "value")
            Assert.Equal("value 70", await seen.Task);
        else
            Assert.Contains("the child refuses -7", await seen.Task, StringComparison.Ordinal);
    }

    // ── F: the parent's fence and deadline come first (D109-2) ────────────────

    // F1: a wait whose child has ended, in a parent past its deadline on the waits' clock, cancels the parent (it still
    // holds its token) and throws DbosWorkflowCancelledException naming the parent; nothing is recorded at its ID.
    public static async Task AnEndedChildInAParentPastItsDeadlineRecordsNothing(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var deadline = AnHourAway();
        var clock = new ManualClock(deadline.AddMinutes(1));
        var started = Signal<string>();
        var gate = Signal();
        var outcome = Signal<int>();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            started.TrySetResult(child.WorkflowId);
            await gate.Task;
            try
            {
                outcome.TrySetResult(await child.GetResultAsync());
            }
            catch (Exception ex)
            {
                outcome.TrySetException(ex);
                throw;
            }
            return "ended";
        }, db => db.Clock = clock);
        var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions() with { Deadline = deadline });
        var childId = await started.Task.WaitAsync(Wait);
        var direct = process.Dbos.GetResultAsync<int>(childId); // outside the body: not recorded
        await DriveAsync(clock, direct);
        Assert.Equal(10, await direct);

        gate.TrySetResult();

        var cancelled = await Assert.ThrowsAsync<DbosWorkflowCancelledException>(() => outcome.Task.WaitAsync(Wait));
        Assert.Equal(parent.WorkflowId, cancelled.WorkflowId);
        Assert.Equal(WorkflowState.Cancelled, (await process.Dbos.GetWorkflowStatusAsync(parent.WorkflowId))!.Status);
        Assert.Equal([Started(0, childId)], await OperationsOf(process.Dbos, parent.WorkflowId));
    }

    // F2: the replay of a recorded wait is fenced too: a parent cancelled, past its deadline, or whose token another
    // execution took, throws there instead of returning the recorded end.
    public static async Task AReplayOfARecordedWaitIsFencedByItsParent(ChildWorkflowDialect dialect, string by)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var deadline = AnHourAway();
        var first = Signal<int>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            first.TrySetResult(await child.GetResultAsync());
        }, options: new StartWorkflowOptions() with { Deadline = deadline });
        Assert.Equal(10, await first.Task);

        var clock = new ManualClock(by == "deadline" ? deadline.AddMinutes(1) : DateTimeOffset.UtcNow);
        var reached = Signal();
        var gate = Signal();
        var outcome = Signal<int>();
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            reached.TrySetResult();
            await gate.Task;
            try
            {
                outcome.TrySetResult(await child.GetResultAsync());
            }
            catch (Exception ex)
            {
                outcome.TrySetException(ex);
                throw;
            }
            return "ended";
        }, db => db.Clock = clock);
        await reached.Task.WaitAsync(Wait);
        if (by == "cancel")
            await restarted.Dbos.CancelWorkflowAsync(parentId);
        else if (by == "token")
            await TakeTheTokenAsync(dialect, parentId);
        gate.TrySetResult();

        var thrown = await Assert.ThrowsAnyAsync<DbosException>(() => outcome.Task.WaitAsync(Wait));
        Assert.Equal(by == "token" ? typeof(DbosWorkflowOwnershipLostException) : typeof(DbosWorkflowCancelledException), thrown.GetType());
        Assert.Equal(parentId, WorkflowIdOf(thrown));
        if (by == "deadline")
            Assert.Equal(WorkflowState.Cancelled, (await restarted.Dbos.GetWorkflowStatusAsync(parentId))!.Status);
        Assert.Equal([Started(0, $"{parentId}-0"), Waited(1, $"{parentId}-0")], await OperationsOf(restarted.Dbos, parentId));
    }

    // F3: the record is written only under the body's token, and a refused write reads the parent's fence: a parent whose
    // token another execution took just before the write throws DbosWorkflowOwnershipLostException, one cancelled just
    // before it DbosWorkflowCancelledException, and nothing is recorded.
    public static async Task AWaitWhoseParentLostItsTokenBeforeTheWriteRecordsNothing(ChildWorkflowDialect dialect, string by)
    {
        var parentId = NewId("parent");
        var outcome = Signal<int>();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            try
            {
                outcome.TrySetResult(await child.GetResultAsync());
            }
            catch (Exception ex)
            {
                outcome.TrySetException(ex);
                throw;
            }
            return "ended";
        }, db => db.WaitRecordBeforeWrite = (_, _) => by == "token"
            ? TakeTheTokenAsync(dialect, parentId)
            : dialect.Execute("UPDATE {T}workflow_status SET status = 'CANCELLED', owner_xid = NULL WHERE workflow_uuid = @Id", [("Id", parentId)]));
        await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => outcome.Task.WaitAsync(Wait));
        Assert.Equal(by == "token" ? typeof(DbosWorkflowOwnershipLostException) : typeof(DbosWorkflowCancelledException), thrown.GetType());
        Assert.Equal(parentId, WorkflowIdOf(thrown));
        Assert.Equal([Started(0, $"{parentId}-0")], await OperationsOf(process.Dbos, parentId));
    }

    // F4: a write whose reply was lost (a retryable fault after its commit) is tried again; the retry meets the row it
    // wrote, validates it and returns its end: one record.
    public static async Task ALostReplyOfTheWaitsWriteReturnsTheRecordedEnd(ChildWorkflowDialect dialect)
    {
        var faults = 0;
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{await child.GetResultAsync()}";
        }, db => db.WaitRecordAfterWrite = _ =>
        {
            if (Interlocked.Increment(ref faults) == 1)
                throw dialect.RetryableFault();
            return Task.CompletedTask;
        });
        var parent = await StartParent(process.Dbos);

        Assert.Equal("10", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([Started(0, $"{parent.WorkflowId}-0"), Waited(1, $"{parent.WorkflowId}-0")], await OperationsOf(process.Dbos, parent.WorkflowId));
        Assert.NotEqual(0, faults);
    }

    // F5: a racer's row of another kind at the wait's ID (a step) is not taken for the wait: the wait throws
    // DbosUnexpectedStepException, and the racer's row stays.
    public static async Task ARacersStepAtTheWaitsIdIsRefused(ChildWorkflowDialect dialect)
    {
        var parentId = NewId("parent");
        DbosUnexpectedStepException? refused = null;
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => child.GetResultAsync());
            return "refused";
        }, db => db.WaitRecordBeforeWrite = (functionId, _) => dialect.Execute(
            "INSERT INTO {T}operation_outputs (workflow_uuid, function_id, function_name) VALUES (@Id, @FunctionId, 'racer')",
            [("Id", parentId), ("FunctionId", functionId)]));
        var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));

        Assert.Equal("refused", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal((parentId, 1), (refused!.WorkflowId, refused.StepId));
        Assert.StartsWith(ChildNames.GetResult, refused.AttemptedName, StringComparison.Ordinal);
        Assert.StartsWith("racer", refused.RecordedName, StringComparison.Ordinal);
        Assert.Equal([Started(0, $"{parentId}-0"), Step(1, "racer")], await OperationsOf(process.Dbos, parentId));
    }

    // ── D: during the wait ────────────────────────────────────────────────────

    // D1 (D109-2): a wait on a held child ends, with nothing recorded, on the caller's token; on its parent's cancel, lost
    // token or other end (a row no longer PENDING, its token kept), read at its next poll; and at its parent's deadline
    // on its clock. Its delays are cut to the time
    // left: two of the poll interval, then the half interval left. At the deadline it cancels the parent while the
    // parent holds its token; when that cancel changes nothing (the token was taken, or the parent was cancelled, just
    // before it), it reads the parent again, and that read gives the end.
    public static async Task AWaitEndsOnItsCallersTokenOrItsParentsEndAndRecordsNothing(ChildWorkflowDialect dialect, string by)
    {
        var hold = Signal();
        var counters = new ChildCounters { Hold = hold };
        var deadline = AnHourAway();
        var atTheDeadline = by.StartsWith("deadline", StringComparison.Ordinal);
        var clock = new ManualClock(atTheDeadline ? deadline - TimeSpan.FromMilliseconds(2500) : DateTimeOffset.UtcNow);
        var parentId = NewId("parent");
        using var caller = new CancellationTokenSource();
        var started = Signal<string>();
        var outcome = Signal<int>();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            started.TrySetResult(child.WorkflowId);
            try
            {
                outcome.TrySetResult(await child.GetResultAsync(caller.Token));
            }
            catch (Exception ex)
            {
                outcome.TrySetException(ex);
                throw;
            }
            return "ended";
        }, db =>
        {
            db.Clock = clock;
            if (by == "deadline-token")
                db.WaitBeforeDeadlineCancel = _ => TakeTheTokenAsync(dialect, parentId);
            else if (by == "deadline-cancelled")
                db.WaitBeforeDeadlineCancel = _ => dialect.Execute(
                    "UPDATE {T}workflow_status SET status = 'CANCELLED' WHERE workflow_uuid = @Id", [("Id", parentId)]);
        });
        try
        {
            await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId) with { Deadline = deadline });
            var childId = await started.Task.WaitAsync(Wait);
            await counters.Entered(childId).WaitAsync(Wait);
            await clock.WhenArmedAsync().WaitAsync(Wait); // the wait read the child's row, and waits for its next poll

            switch (by)
            {
                case "caller":
                    await caller.CancelAsync();
                    break;
                case "cancel":
                    await process.Dbos.CancelWorkflowAsync(parentId);
                    clock.Advance(Poll);
                    break;
                case "token":
                    await TakeTheTokenAsync(dialect, parentId);
                    clock.Advance(Poll);
                    break;
                case "ended":
                    await dialect.Execute("UPDATE {T}workflow_status SET status = 'ERROR' WHERE workflow_uuid = @Id", [("Id", parentId)]);
                    clock.Advance(Poll);
                    break;
                default: // the deadline is 2.5 s away: two delays of the poll interval, then one cut to the 0.5 s left
                    clock.Advance(Poll);
                    await clock.WhenArmedAsync().WaitAsync(Wait);
                    clock.Advance(Poll);
                    await clock.WhenArmedAsync().WaitAsync(Wait);
                    Assert.False(outcome.Task.IsCompleted);
                    clock.Advance(TimeSpan.FromMilliseconds(500));
                    break;
            }

            var thrown = await Assert.ThrowsAnyAsync<Exception>(() => outcome.Task.WaitAsync(Wait));
            if (by == "caller")
            {
                Assert.IsAssignableFrom<OperationCanceledException>(thrown);
            }
            else
            {
                Assert.Equal(
                    by is "token" or "ended" or "deadline-token" ? typeof(DbosWorkflowOwnershipLostException) : typeof(DbosWorkflowCancelledException),
                    thrown.GetType());
                Assert.Equal(parentId, WorkflowIdOf(thrown));
            }
            if (by == "deadline")
                Assert.Equal(WorkflowState.Cancelled, (await process.Dbos.GetWorkflowStatusAsync(parentId))!.Status);
            Assert.Equal([Started(0, childId)], await OperationsOf(process.Dbos, parentId));
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    // ── L: the live handle (D109-4) ───────────────────────────────────────────

    // L1 (PostgreSQL, as PR 1's D108-22): the live handle of a child whose start race outlasted the database retries
    // faults with the transient DbosWorkflowExecutionConflictException while the child's row is still PENDING under the
    // execution that admitted it. The wait rethrows it unrecorded: the parent stays PENDING, and its recovery after a
    // simulated restart replays the wait, which records the child's end.
    public static async Task ALiveTransientIsRethrownUnrecordedAndTheRecoveryRecordsTheEnd(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        var attempts = new ConcurrentQueue<int>();
        var armed = Signal(); // the inner start only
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
            return await child.GetResultAsync();
        }

        string outerId;
        await using (var racing = await LaunchAsync(dialect, executorId, counters, Body,
            configure: db => RaceTheInnerStart(dialect, db, takenId, armed, attempts)))
        {
            var outer = await StartParent(racing.Dbos);
            outerId = outer.WorkflowId;
            var conflict = await Assert.ThrowsAsync<DbosWorkflowExecutionConflictException>(() => outer.GetResultAsync().WaitAsync(Wait));
            Assert.Equal(takenId, conflict.WorkflowId);
            Assert.Equal(WorkflowState.Pending, (await racing.Dbos.GetWorkflowStatusAsync(outerId))!.Status);
            Assert.Equal([Started(0, $"{outerId}-0", ChildNames.Parent)], await OperationsOf(racing.Dbos, outerId));
        }

        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal($"{takenId}=20", await restarted.Dbos.GetResultAsync<string>(outerId).WaitAsync(Wait));
        Assert.Equal([Started(0, $"{outerId}-0", ChildNames.Parent), Waited(1, $"{outerId}-0")], await OperationsOf(restarted.Dbos, outerId));
    }

    // L2 (PostgreSQL): the same transient, but another execution claimed the child's row (its owner token changed)
    // before the wait read it: the flag is stale, so the wait ignores it and polls on, one read per interval of its
    // clock (no spin on the ended task), until the row's later end, which it returns and records.
    public static async Task AStaleLiveTransientIsIgnoredAndTheWaitGetsTheLaterEnd(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var takenId = NewId("taken");
        var outerId = NewId("outer");
        var childId = $"{outerId}-0";
        var attempts = new ConcurrentQueue<int>();
        var armed = Signal();
        var innerFailed = Signal();
        var live = Signal<Task<string>>();
        var started = Signal();
        var gate = Signal();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var log = new StatementLog { When = () => DbosContextHolder.Get()?.WorkflowId == outerId };
        await InsertRowAsync(dialect, takenId);
        async Task<string> Body(ParentContext c, int n)
        {
            if (n == 2)
            {
                armed.TrySetResult();
                try
                {
                    await StartChild(c.Dbos, n, new StartWorkflowOptions(takenId));
                }
                catch (DbosWorkflowExecutionConflictException)
                {
                    innerFailed.TrySetResult();
                    throw;
                }
                return "unreachable";
            }
            var child = await c.Dbos.StartWorkflowAsync<string>(ChildNames.Parent, ChildNames.ParentClass, null, [2]);
            if (child is WorkflowHandleTcs<string> running)
                live.TrySetResult(running.Live);
            started.TrySetResult();
            await gate.Task;
            return await child.GetResultAsync();
        }
        await using var racing = await LaunchCountedAsync(dialect, NewExecutorId(), counters, Body, log, db =>
        {
            RaceTheInnerStart(dialect, db, takenId, armed, attempts);
            db.Clock = clock;
        });
        var source = await StartContextChild(racing.Dbos, new StartWorkflowOptions()); // a string end, outside any body
        var laterEnd = await source.GetResultAsync().WaitAsync(Wait);
        var outer = await StartParent(racing.Dbos, options: new StartWorkflowOptions(outerId));
        await started.Task.WaitAsync(Wait);
        await innerFailed.Task.WaitAsync(Wait);
        // The body's throw comes before the executor faults the child's live task: wait for that fault itself, so no
        // live wake comes after the gate opens, while the clock stands still.
        var fault = await Record.ExceptionAsync(async () => await (await live.Task.WaitAsync(Wait)).WaitAsync(Wait));
        Assert.True(fault is DbosWorkflowExecutionConflictException { IsTransient: true }, $"{fault}");
        await TakeTheTokenAsync(dialect, childId);
        gate.TrySetResult();

        await clock.WhenArmedAsync().WaitAsync(Wait);
        Assert.False(outer.GetResultAsync().IsCompleted);
        for (var i = 0; i < 3; i++)
        {
            var reads = log.Statements.Count;
            // While its clock stands still the wait reads nothing: ten round trips of the test's own see no read of it.
            for (var k = 0; k < 10; k++)
                await dialect.Scalar("SELECT 1", []);
            Assert.Equal(reads, log.Statements.Count);
            clock.Advance(Poll);
            await clock.WhenArmedAsync().WaitAsync(Wait);
            Assert.Equal(reads + 1, log.Statements.Count);
        }
        await CopyEndAsync(dialect, childId, source.WorkflowId);
        clock.Advance(Poll);

        Assert.Equal(laterEnd, await outer.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([Started(0, childId, ChildNames.Parent), Waited(1, childId)], await OperationsOf(racing.Dbos, outerId));
    }

    // ── I: which waits are recorded (D109-5) ──────────────────────────────────

    // I1: a wait in a body on a handle that another issuer gave is not recorded and takes no function ID: a client that
    // wraps this instance's system database, a second instance on the same system database object, and another
    // instance. The step after it takes the ID next to the start's.
    public static async Task AWaitOnAnotherIssuersHandleIsNotRecorded(ChildWorkflowDialect dialect, string issuer)
    {
        var counters = new ChildCounters();
        SystemDatabase? database = null;
        Func<string, Task<int>>? waitElsewhere = null;
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            var value = await waitElsewhere!(child.WorkflowId);
            return $"{value}+1={await c.Steps.AddOneAsync(value)}";
        }, db => database = db);
        await using var client = new DbosClient(database!);
        await using var other = issuer == "client"
            ? null
            : await LaunchCoreAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"), serializer: null,
                issuer == "shared-instance" ? _ => database! : dialect.NewDatabase);
        waitElsewhere = issuer == "client"
            ? id => client.RetrieveWorkflow<int>(id).GetResultAsync()
            : id => other!.Dbos.RetrieveWorkflow<int>(id).GetResultAsync();
        var parent = await StartParent(process.Dbos);

        Assert.Equal("10+1=11", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(
            [Started(0, $"{parent.WorkflowId}-0"), Step(1, nameof(IChildTestSteps.AddOneAsync))],
            await OperationsOf(process.Dbos, parent.WorkflowId));
    }

    // I2: a handle that RetrieveWorkflow gave takes no ID until it is awaited; its wait and Dbos.GetResultAsync in a
    // body are recorded, and replayed after the child's row was rewritten.
    public static async Task ARetrieveAndAResultByIdInABodyAreRecorded(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        static async Task<string> Body(ParentContext c, int n)
        {
            var child = await StartChild(c.Dbos, n);
            var retrieved = c.Dbos.RetrieveWorkflow<int>(child.WorkflowId);
            var next = await c.Steps.AddOneAsync(n);
            var viaHandle = await retrieved.GetResultAsync();
            var byId = await c.Dbos.GetResultAsync<int>(child.WorkflowId);
            return $"{next}|{viaHandle}|{byId}";
        }
        var first = Signal<string>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await Body(c, n)));
        var childId = $"{parentId}-0";
        Assert.Equal("2|10|10", await first.Task);

        await RewriteEndAsync(dialect, childId, 9);
        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal("2|10|10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(
            [Started(0, childId), Step(1, nameof(IChildTestSteps.AddOneAsync)), Waited(2, childId), Waited(3, childId)],
            await OperationsOf(restarted.Dbos, parentId));
    }

    // I3: waits outside a body and in a step are not recorded, as before.
    public static async Task AWaitOutsideABodyOrInAStepIsNotRecorded(ChildWorkflowDialect dialect)
    {
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{await c.Steps.AwaitInAStepAsync(child.WorkflowId)}";
        });
        var parent = await StartParent(process.Dbos);
        var topLevel = await StartChild(process.Dbos, 3);

        Assert.Equal("20", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(30, await topLevel.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(30, await process.Dbos.RetrieveWorkflow<int>(topLevel.WorkflowId).GetResultAsync().WaitAsync(Wait));
        Assert.Equal(30, await process.Dbos.GetResultAsync<int>(topLevel.WorkflowId).WaitAsync(Wait));
        Assert.Equal(
            [Started(0, $"{parent.WorkflowId}-0"), Step(1, nameof(IChildTestSteps.AwaitInAStepAsync))],
            await OperationsOf(process.Dbos, parent.WorkflowId));
        Assert.Empty(await OperationsOf(process.Dbos, topLevel.WorkflowId));
    }

    // ── M: replay mismatches at a wait's ID (D109-1, D109-9) ──────────────────

    // M1: a replay that meets another operation at a wait's ID, or a wait that meets another operation or target at its
    // recorded ID, is refused with DbosUnexpectedStepException, and runs nothing.
    public static async Task AReplayThatMeetsAnotherOperationAtAWaitsIdIsRefused(ChildWorkflowDialect dialect, string meets)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        string? otherId = null;
        if (meets == "other-target")
        {
            await using var other = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"));
            var otherChild = await StartChild(other.Dbos, 5);
            await otherChild.GetResultAsync().WaitAsync(Wait);
            otherId = otherChild.WorkflowId;
        }
        // Each first run ends its children before the stop (a wait in a step is not recorded), so the restart has nothing
        // of them to recover.
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            switch (meets)
            {
                case "wait-at-step":
                    await c.Steps.AwaitInAStepAsync(child.WorkflowId);
                    break;
                case "wait-at-start":
                    var second = await StartChild(c.Dbos, n + 1);
                    await c.Steps.AwaitInAStepAsync(child.WorkflowId);
                    await c.Steps.AwaitInAStepAsync(second.WorkflowId);
                    break;
                default: // the recorded wait at 1
                    await child.GetResultAsync();
                    break;
            }
        });

        DbosUnexpectedStepException? refused = null;
        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(async () =>
            {
                switch (meets)
                {
                    case "step-at-wait":
                        await c.Steps.AddOneAsync(n);
                        break;
                    case "start-at-wait":
                        await StartChild(c.Dbos, n + 1);
                        break;
                    case "other-target":
                        await c.Dbos.RetrieveWorkflow<int>(otherId!).GetResultAsync();
                        break;
                    default:
                        await child.GetResultAsync();
                        break;
                }
            });
            return "refused";
        });

        Assert.Equal("refused", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal((parentId, 1), (refused!.WorkflowId, refused.StepId));
        // Each name says its kind (and a wait its awaited ID when only those differ), whichever side meets which.
        var wait = $"{ChildNames.GetResult} (a recorded wait)";
        var (attempted, recorded) = meets switch
        {
            "step-at-wait" => ($"{nameof(IChildTestSteps.AddOneAsync)} (a step)", wait),
            "start-at-wait" => ($"{ChildNames.Child} (a child workflow start)", wait),
            "other-target" => ($"{ChildNames.GetResult} (a recorded wait of {otherId})", $"{ChildNames.GetResult} (a recorded wait of {parentId}-0)"),
            "wait-at-step" => (wait, $"{nameof(IChildTestSteps.AwaitInAStepAsync)} (a step)"),
            _ => (wait, $"{ChildNames.Child} (a child workflow start)"),
        };
        Assert.Equal((attempted, recorded), (refused.AttemptedName, refused.RecordedName));
        Assert.Equal(1, counters.Entries($"{parentId}-0"));
        Assert.Equal(meets == "wait-at-start" ? 1 : 0, counters.Entries($"{parentId}-1"));
        Assert.Equal(meets == "wait-at-start" ? 2 : 1, counters.Total - (meets == "other-target" ? 1 : 0));
    }

    // M2: waits take their IDs in their call order: same-name siblings awaited in the reverse of their start order, and
    // two waits in one Task.WhenAll (each ID is taken when its wait is called). Each replay returns its own child's
    // end.
    public static async Task WaitsTakeTheirIdsInTheirCallOrder(ChildWorkflowDialect dialect, string how)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        async Task<string> Body(ParentContext c, int n)
        {
            var a = await StartChild(c.Dbos, 1);
            var b = await StartChild(c.Dbos, 2);
            if (how == "reverse")
            {
                var fromB = await b.GetResultAsync();
                return $"{await a.GetResultAsync()}|{fromB}";
            }
            var both = await Task.WhenAll(a.GetResultAsync(), b.GetResultAsync());
            return $"{both[0]}|{both[1]}";
        }
        var first = Signal<string>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await Body(c, n)));
        var (a, b) = ($"{parentId}-0", $"{parentId}-1");
        Assert.Equal("10|20", await first.Task);

        await RewriteEndAsync(dialect, a, 7);
        await RewriteEndAsync(dialect, b, 8);
        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal("10|20", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        (int, string?, string?)[] expected = how == "reverse"
            ? [Started(0, a), Started(1, b), Waited(2, b), Waited(3, a)]
            : [Started(0, a), Started(1, b), Waited(2, a), Waited(3, b)];
        Assert.Equal(expected, await OperationsOf(restarted.Dbos, parentId));
    }

    // ── N: the missing row (D109-7) ───────────────────────────────────────────

    // N1: a recorded wait on a handle that a child start gave (live, or attached by the replay of the start), and a
    // proxy call's wait, end with DbosNonExistentWorkflowException naming the child when the child's row is gone, and
    // record that end; the replay gives it again.
    public static async Task AMissingChildRowEndsARecordedWaitOnItsStartsHandle(ChildWorkflowDialect dialect, string handle)
    {
        var executorId = NewExecutorId();
        var hold = Signal();
        var counters = new ChildCounters { Hold = handle is "live" or "proxy" ? hold : null };
        var started = Signal<string>();
        var gate = Signal();
        async Task<string> Body(ParentContext c, int n)
        {
            var child = await StartChild(c.Dbos, n);
            started.TrySetResult(child.WorkflowId);
            await gate.Task;
            try
            {
                return $"{child.WorkflowId}={await child.GetResultAsync()}";
            }
            catch (DbosNonExistentWorkflowException ex)
            {
                return $"{ex.WorkflowId} missing";
            }
        }
        static async Task<string> ProxyBody(ParentContext c, int n)
        {
            try
            {
                return $"{await c.Children.ChildAsync(n)}";
            }
            catch (DbosNonExistentWorkflowException ex)
            {
                return $"{ex.WorkflowId} missing";
            }
        }
        try
        {
            string parentId;
            if (handle == "proxy")
            {
                // The call's wait reads the held child's row, then waits for its next poll on the clock; the row goes
                // away before that poll.
                var givenId = NewId("parent");
                var childId = $"{givenId}-0";
                var clock = new ManualClock(DateTimeOffset.UtcNow);
                var first = Signal<string>();
                var stopping = RunUntilHeldAndStopAsync(
                    dialect, executorId, counters, async (c, n) => first.TrySetResult(await ProxyBody(c, n)), db => db.Clock = clock,
                    new StartWorkflowOptions(givenId));
                await counters.Entered(childId).WaitAsync(Wait);
                await clock.WhenArmedAsync().WaitAsync(Wait);
                await DeleteRowAsync(dialect, childId);
                clock.Advance(Poll); // one poll, which finds no row: the end
                Assert.Equal($"{childId} missing", await first.Task.WaitAsync(Wait));
                parentId = await stopping;
            }
            else if (handle == "live")
            {
                var first = Signal<string>();
                var stopping = RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await Body(c, n)));
                var childId = await started.Task.WaitAsync(Wait);
                await counters.Entered(childId).WaitAsync(Wait);
                await DeleteRowAsync(dialect, childId);
                gate.TrySetResult();
                parentId = await stopping;
                Assert.Equal($"{childId} missing", await first.Task);
            }
            else
            {
                // The child ends before the stop (awaited outside the body: no wait is recorded), so the restart attaches.
                parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => await StartChild(c.Dbos, n),
                    beforeStop: async (dbos, id) => Assert.Equal(10, await dbos.GetResultAsync<int>($"{id}-0").WaitAsync(Wait)));
                await DeleteRowAsync(dialect, $"{parentId}-0");
                gate.TrySetResult();
            }

            await using var restarted = await LaunchAsync(dialect, executorId, counters, handle == "proxy" ? ProxyBody : Body);

            Assert.Equal($"{parentId}-0 missing", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
            Assert.Equal([Started(0, $"{parentId}-0"), Waited(1, $"{parentId}-0")], await OperationsOf(restarted.Dbos, parentId));
        }
        finally
        {
            hold.TrySetResult();
        }
    }

    // N2: the other waits keep polling a missing row, as before (the row may come later): a retrieved handle's wait,
    // then Dbos.GetResultAsync, in a body. Both are recorded once the row has its end.
    public static async Task AWaitByIdOfAMissingRowKeepsPollingUntilTheRowComes(ChildWorkflowDialect dialect)
    {
        var futureId = NewId("future");
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var viaHandle = await c.Dbos.RetrieveWorkflow<int>(futureId).GetResultAsync();
            return $"{viaHandle}|{await c.Dbos.GetResultAsync<int>(futureId)}";
        }, db => db.Clock = clock);
        var parent = await StartParent(process.Dbos);

        await clock.WhenArmedAsync().WaitAsync(Wait);
        clock.Advance(Poll);
        await clock.WhenArmedAsync().WaitAsync(Wait); // a second read found no row either, and the wait goes on
        Assert.False(parent.GetResultAsync().IsCompleted);
        await InsertRowAsync(dialect, futureId, name: ChildNames.Child);
        await RewriteEndAsync(dialect, futureId, 4);
        clock.Advance(Poll);

        Assert.Equal("40|40", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal([Waited(0, futureId), Waited(1, futureId)], await OperationsOf(process.Dbos, parent.WorkflowId));
    }

    // ── P: the proxy call (D109-6) ────────────────────────────────────────────

    // P1: a [Workflow] method called through the proxy in a body starts its child at N and waits for it at N+1, and
    // gives the child's durable value in each return shape: T of Task<T> and ValueTask<T> (a record too), nothing for
    // void, Task and ValueTask. Each child body runs once. With the portable serializer the children's rows decode to
    // JSON values, which the call coerces to the method's return type.
    public static async Task AProxyCallStartsItsChildAndGivesItsValueInEachReturnShape(ChildWorkflowDialect dialect, string serializer)
    {
        var counters = new ChildCounters();
        var parentId = NewId("parent");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var a = await c.Shapes.TaskOfTAsync(1);
            var b = await c.Shapes.ValueTaskOfTAsync(2);
            c.Shapes.Void(3);
            await c.Shapes.TaskAsync(4);
            await c.Shapes.ValueTaskAsync(5);
            var p = await c.Shapes.PortableAsync(6);
            return $"{a}|{b}|{p}";
        }, serializer == "portable" ? DbosPortableSerializer.Instance : null);
        // The portable record's round trip outside any body: what the proxy call is held to.
        var direct = await process.Dbos.StartWorkflowAsync<ShapeValue>(ChildNames.ShapePortable, ChildNames.ShapeClass, null, [7]);
        Assert.Equal(new ShapeValue(7, "value 7"), await process.Dbos.GetResultAsync<ShapeValue>(direct.WorkflowId).WaitAsync(Wait));

        var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));

        Assert.Equal($"10|20|{new ShapeValue(6, "value 6")}", await parent.GetResultAsync().WaitAsync(Wait));
        string[] names = [ChildNames.ShapeTaskOfT, ChildNames.ShapeValueTaskOfT, ChildNames.ShapeVoid, ChildNames.ShapeTask, ChildNames.ShapeValueTask, ChildNames.ShapePortable];
        Assert.Equal(
            names.SelectMany((name, k) => new[] { Started(2 * k, $"{parentId}-{2 * k}", name), Waited((2 * k) + 1, $"{parentId}-{2 * k}") }),
            await OperationsOf(process.Dbos, parentId));
        Assert.All(Enumerable.Range(0, names.Length), k => Assert.Equal(1, counters.Entries($"{parentId}-{2 * k}")));
        if (serializer == "portable")
            Assert.Equal(DbosPortableSerializer.SerializerName, await dialect.Scalar(
                "SELECT serialization FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", $"{parentId}-10")]));
    }

    // P2: proxy calls in concurrent flows of one body each take a pair of IDs at once: no other call's start or wait
    // comes between a call's start at N and its wait at N+1.
    public static async Task ProxyCallsInConcurrentFlowsTakeUnsplitPairsOfIds(ChildWorkflowDialect dialect)
    {
        const int Calls = 8;
        var parentId = NewId("parent");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            var go = Signal();
            var ready = 0;
            var calls = Enumerable.Range(1, Calls).Select(i => Task.Run(async () =>
            {
                if (Interlocked.Increment(ref ready) == Calls)
                    go.TrySetResult();
                await go.Task;
                return await c.Children.ChildAsync(i);
            })).ToArray();
            return string.Join(',', await Task.WhenAll(calls));
        });
        var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));

        Assert.Equal(string.Join(',', Enumerable.Range(1, Calls).Select(i => i * 10)), await parent.GetResultAsync().WaitAsync(Wait));
        var operations = await OperationsOf(process.Dbos, parentId);
        Assert.Equal(
            Enumerable.Range(0, Calls).SelectMany(k => new[] { Started(2 * k, $"{parentId}-{2 * k}"), Waited((2 * k) + 1, $"{parentId}-{2 * k}") }),
            operations);
    }

    // P3: across a simulated restart, a proxy call's replay attaches to its recorded child and replays its recorded
    // wait: the child body runs once.
    public static async Task AProxyCallsChildRunsOnceAcrossARestart(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var first = Signal<int>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await c.Children.ChildAsync(n)));
        var childId = $"{parentId}-0";
        Assert.Equal(10, await first.Task);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) => $"{await c.Children.ChildAsync(n)}");

        Assert.Equal("10", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries(childId));
        Assert.Equal([Started(0, childId), Waited(1, childId)], await OperationsOf(restarted.Dbos, parentId));
    }

    // P4: a proxy call whose start at N is refused (another workflow's row at the child's ID: PR 1's recorded refusal)
    // keeps N+1: the next operation takes N+2.
    public static async Task AProxyCallKeepsItsWaitsIdWhenItsStartIsRefused(ChildWorkflowDialect dialect)
    {
        var parentId = NewId("parent");
        await InsertRowAsync(dialect, $"{parentId}-0");
        await using var process = await LaunchAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            string refusal;
            try
            {
                await c.Children.ChildAsync(n);
                refusal = "none";
            }
            catch (DbosConflictingWorkflowException ex)
            {
                refusal = ex.WorkflowId;
            }
            return $"{refusal}|{await c.Steps.AddOneAsync(n)}";
        });
        var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));

        Assert.Equal($"{parentId}-0|2", await parent.GetResultAsync().WaitAsync(Wait));
        var operations = await OperationsOf(process.Dbos, parentId);
        Assert.Equal([0, 2], operations.Select(o => o.Item1));
        Assert.Equal($"{parentId}-0", operations[0].Item3);
        Assert.Equal(Step(2, nameof(IChildTestSteps.AddOneAsync)), operations[1]);
    }

    // P5: a proxy call and a handle's wait on a failing child throw the same type and message, before and after a
    // replay: a child whose task fails ("async"), and one that throws before it returns its task ("at-once"), whose
    // recorded error is the reflection wrapper (as on main).
    public static async Task AProxyCallFailsAsAHandlesWaitDoesBeforeAndAfterAReplay(ChildWorkflowDialect dialect, string fails)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var name = fails == "async" ? ChildNames.Child : ChildNames.AtOnceChild;
        static string Describe(Exception ex) => $"{ex.GetType().FullName}: {ex.Message}";
        async Task<string> Body(ParentContext c, int n)
        {
            string viaProxy, viaHandle;
            try
            {
                _ = fails == "async" ? await c.Children.ChildAsync(-n) : await c.Children.AtOnceChildAsync(-n);
                viaProxy = "no failure";
            }
            catch (Exception ex)
            {
                viaProxy = Describe(ex);
            }
            var handle = await c.Dbos.StartWorkflowAsync<int>(name, ChildNames.ChildClass, null, [-n]);
            try
            {
                await handle.GetResultAsync();
                viaHandle = "no failure";
            }
            catch (Exception ex)
            {
                viaHandle = Describe(ex);
            }
            return $"{viaProxy} / {viaHandle}";
        }
        var first = Signal<string>();
        var parentId = await RunUntilHeldAndStopAsync(dialect, executorId, counters, async (c, n) => first.TrySetResult(await Body(c, n)));
        var failure = fails == "async"
            ? $"{typeof(InvalidOperationException).FullName}: the child refuses -1"
            : Describe(new TargetInvocationException(null));
        Assert.Equal($"{failure} / {failure}", await first.Task);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, Body);

        Assert.Equal($"{failure} / {failure}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(
            [Started(0, $"{parentId}-0", name), Waited(1, $"{parentId}-0"), Started(2, $"{parentId}-2", name), Waited(3, $"{parentId}-2")],
            await OperationsOf(restarted.Dbos, parentId));
    }

    // P6: a proxy call in a step is refused with InvalidOperationException (D1) and starts nothing.
    public static async Task AProxyCallInAStepIsRefused(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            try
            {
                await c.Steps.CallTheChildThroughTheProxyAsync(n);
                return "no refusal";
            }
            catch (InvalidOperationException)
            {
                return "refused";
            }
        });
        var parent = await StartParent(process.Dbos);

        Assert.Equal("refused", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(0, counters.Total);
        Assert.Empty(await ChildrenOf(process.Dbos, parent.WorkflowId));
    }

    // P7: outside a body, and through another instance's proxy in a body or in one of its steps, a proxy call still
    // throws NotSupportedException (D2, D110-7), and starts nothing; only the step records its error.
    public static async Task AProxyCallOutsideABodyOrThroughAnotherInstanceIsUnchanged(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var other = await LaunchAsync(dialect, NewExecutorId(), counters, (_, _) => Task.FromResult("unused"));
        static async Task<string> Refusal(Func<Task<int>> call)
        {
            try
            {
                await call();
                return "no refusal";
            }
            catch (NotSupportedException)
            {
                return "not supported";
            }
            catch (Exception ex)
            {
                return ex.GetType().Name;
            }
        }
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            c.OtherChildren = other.Context.Children;
            var inTheBody = await Refusal(() => other.Context.Children.ChildAsync(n));
            var inAStep = await Refusal(() => c.Steps.CallAnotherInstancesChildAsync(n));
            return $"{inTheBody}|{inAStep}";
        });

        await Assert.ThrowsAsync<NotSupportedException>(() => process.Context.Children.ChildAsync(1));
        var parent = await StartParent(process.Dbos);
        Assert.Equal("not supported|not supported", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(0, counters.Total);
        Assert.Equal([(0, nameof(IChildTestSteps.CallAnotherInstancesChildAsync), (string?)null)], await OperationsOf(process.Dbos, parent.WorkflowId));
    }

    // P8: a proxy call's CancellationToken is its caller's only (D110-5). Its child's inputs hold null in the token's
    // slot, and its body gets CancellationToken.None, live and when a later launch claims it again; the caller's token,
    // cancelled, ends the call's wait, and the child runs on to its end.
    public static async Task AProxyCallsTokenIsItsCallersOnly(ChildWorkflowDialect dialect)
    {
        // Live: the caller cancels its token while the child is held.
        var counters = new ChildCounters { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var caller = new CancellationTokenSource();
        var parentId = NewId("parent");
        var childId = $"{parentId}-0";
        await using (var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            try
            {
                return await c.Children.TokenChildAsync(n, caller.Token);
            }
            catch (OperationCanceledException)
            {
                return "the call was cancelled";
            }
        }))
        {
            var parent = await StartParent(process.Dbos, options: new StartWorkflowOptions(parentId));
            var ended = parent.GetResultAsync();
            if (await Task.WhenAny(counters.Entered(childId), ended).WaitAsync(Wait) == ended)
                Assert.Fail($"The parent ended before its child started: {await ended}"); // a failed call throws here
            var inputs = (string)(await dialect.Scalar(
                "SELECT inputs FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", childId)]))!;
            Assert.Equal(new object?[] { 1, null }, (object?[])DbosJsonSerializer.Instance.Deserialize(inputs)!);

            await caller.CancelAsync();
            Assert.Equal("the call was cancelled", await parent.GetResultAsync().WaitAsync(Wait));
            Assert.Equal(WorkflowState.Pending, (await process.Dbos.GetWorkflowStatusAsync(childId))!.Status);
            counters.Hold.TrySetResult();
            Assert.Equal("10 False", await process.Dbos.GetResultAsync<string>(childId).WaitAsync(Wait));
            Assert.Equal(1, counters.Entries(childId));
        }

        // Claimed again: the child's first run is held when its DBOS instance is disposed (the call's wait ended by its
        // token before that); the next launch recovers it from its inputs, and the replayed call waits for it.
        var executorId = NewExecutorId();
        var held = new ChildCounters { Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var stop = new CancellationTokenSource();
        var heldCall = Task.CompletedTask;
        var recoveredId = await RunUntilHeldAndStopAsync(dialect, executorId, held, async (c, n) =>
        {
            heldCall = c.Children.TokenChildAsync(n, stop.Token);
            var entered = held.Entered($"{DbosContext.GetWorkflowId()}-0");
            if (await Task.WhenAny(entered, heldCall).WaitAsync(Wait) == heldCall)
                await heldCall; // a failed call throws here
            await entered;
        }, beforeStop: async (_, _) =>
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => heldCall).WaitAsync(Wait);
        });
        held.Hold = null;
        using var replayed = new CancellationTokenSource();
        await using var restarted = await LaunchAsync(dialect, executorId, held, (c, n) => c.Children.TokenChildAsync(n, replayed.Token));

        Assert.Equal("10 False", await restarted.Dbos.GetResultAsync<string>(recoveredId).WaitAsync(Wait));
        Assert.Equal(2, held.Entries($"{recoveredId}-0"));
    }

    // ── C: what a start and a wait send (DC-13, D109-10) ──────────────────────

    // C1: a child start and a wait on its ended child send the same statements whatever the parent's history (none, or
    // a few hundred steps), eight of them: each statement on the operations names its function ID, and two of them
    // write an operation (the start's record and the wait's).
    public static async Task AStartAndAWaitSendTheSameKeyedStatementsWhateverTheParentsHistory(ChildWorkflowDialect dialect)
    {
        const int History = 200;
        var log = new StatementLog();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        string? counted = null; // the workflow whose start and wait are counted now
        log.When = () => counted is { } id && DbosContextHolder.Get()?.WorkflowId == id;
        var started = Signal<string>();
        var gate = Signal();
        await using var process = await LaunchCountedAsync(dialect, NewExecutorId(), new ChildCounters(), async (c, n) =>
        {
            for (var i = 0; i < n; i++)
                await c.Steps.AddOneAsync(i);
            var parentId = DbosContext.GetWorkflowId()!;
            counted = parentId;
            var child = await StartChild(c.Dbos, 1);
            counted = null;
            started.TrySetResult(child.WorkflowId);
            await gate.Task;
            counted = parentId;
            var value = await child.GetResultAsync();
            counted = null;
            return $"{value}";
        }, log, db => db.Clock = clock);

        async Task<(List<string> Start, List<string> Wait)> SentAsync(int history)
        {
            log.Clear();
            (started, gate) = (Signal<string>(), Signal());
            var parent = await StartParent(process.Dbos, history);
            var childId = await started.Task.WaitAsync(Wait);
            List<string> start = [.. log.Statements]; // the start has returned: all of its statements are logged
            var ended = process.Dbos.GetResultAsync<int>(childId); // outside the parent's flow: not counted
            await DriveAsync(clock, ended);
            Assert.Equal(start, log.Statements);
            gate.TrySetResult();
            Assert.Equal("10", await parent.GetResultAsync().WaitAsync(Wait));
            return (start, [.. log.Statements.Skip(start.Count)]);
        }

        var withoutHistory = await SentAsync(0);
        var withHistory = await SentAsync(History);

        Assert.Equal(withoutHistory.Start, withHistory.Start);
        Assert.Equal(withoutHistory.Wait, withHistory.Wait);
        // The start's five (the parent's fence, its replay read, the child's row, its read back, the start's record) and
        // the wait's three (its replay read with the parent's fence, one poll of the ended child, its record); each
        // writes one operation.
        Assert.Equal((5, 3), (withHistory.Start.Count, withHistory.Wait.Count));
        foreach (var sent in new[] { withHistory.Start, withHistory.Wait })
        {
            Assert.All(
                sent.Where(s => s.Contains("operation_outputs", StringComparison.Ordinal)),
                s => Assert.Contains("function_id", s, StringComparison.Ordinal));
            Assert.Equal(1, sent.Count(s => s.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) && s.Contains("operation_outputs", StringComparison.Ordinal)));
        }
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
// writer holds a workflow row, a fault that its retry takes, and a system database that logs its data statements.
internal sealed record ChildWorkflowDialect(
    string Name,
    Func<DbosBuilder> NewBuilder,
    Func<IDbosSerializer, SystemDatabase> NewDatabase,
    Func<string, (string Name, object? Value)[], Task> Execute,
    Func<string, (string Name, object? Value)[], Task<object?>> Scalar,
    Func<string, Task<bool>> RowIsLocked,
    Func<Exception> RetryableFault,
    Func<IDbosSerializer, StatementLog, SystemDatabase> NewCountingDatabase);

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
            () => new PostgresException("the connection was lost after the commit", "ERROR", "ERROR", "08006"),
            (serializer, log) => new PostgresSystemDatabase(
                new NpgsqlDataSourceBuilder(_fixture.ConnectionString).UseLoggerFactory(new StatementLogLoggerFactory(log)).Build(),
                Schema, ownsDataSource: true, serializer));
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
    [Theory, InlineData("by-id"), InlineData("retrieved")] public Task AWaitOfABodyForItsOwnResultIsRefused(string how) => ChildWorkflowScenarios.AWaitOfABodyForItsOwnResultIsRefused(_dialect, how);
    [Fact] public Task ASelfWaitIsRefusedAgainOnTheReplay() => ChildWorkflowScenarios.ASelfWaitIsRefusedAgainOnTheReplay(_dialect);
    [Theory, InlineData("start"), InlineData("queued"), InlineData("proxy")] public Task AChildStartOfAWorkflowNamedLikeAWaitIsRefused(string how) => ChildWorkflowScenarios.AChildStartOfAWorkflowNamedLikeAWaitIsRefused(_dialect, how);
    [Fact] public Task AChildNamedLikeAWaitIsRefusedAgainOnTheReplay() => ChildWorkflowScenarios.AChildNamedLikeAWaitIsRefusedAgainOnTheReplay(_dialect);
    [Fact] public Task AWorkflowOrAStepNamedLikeAWaitRunsAsBeforeOutsideAChildStart() => ChildWorkflowScenarios.AWorkflowOrAStepNamedLikeAWaitRunsAsBeforeOutsideAChildStart(_dialect);
    [Fact] public Task AChildNamedLikeAWaitInAnotherCaseIsAnyChild() => ChildWorkflowScenarios.AChildNamedLikeAWaitInAnotherCaseIsAnyChild(_dialect);
    [Fact] public Task TheDatabaseRefusesAChildStartNamedLikeAWait() => ChildWorkflowScenarios.TheDatabaseRefusesAChildStartNamedLikeAWait(_dialect);
    [Fact] public Task AWaitsRecordStoresTheAwaitedRowsEndAsStored() => ChildWorkflowScenarios.AWaitsRecordStoresTheAwaitedRowsEndAsStored(_dialect);
    [Fact] public Task AStartBesideAHeldStepIsAChildStart() => ChildWorkflowScenarios.AStartBesideAHeldStepIsAChildStart(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task AStartThroughAnotherInstanceInABodyIsNotAChild() => ChildWorkflowScenarios.AStartThroughAnotherInstanceInABodyIsNotAChild(_dialect);
    [Fact] public Task ARefusalIsRecordedInTheParentRowsFormat() => ChildWorkflowScenarios.ARefusalIsRecordedInTheParentRowsFormat(_dialect);
    [Fact] public Task A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A024ParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A024ParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Theory, InlineData("class"), InlineData("instance")] public Task AChildIdOfAnotherRegistrationIsARecordedRefusal(string differs) => ChildWorkflowScenarios.AChildIdOfAnotherRegistrationIsARecordedRefusal(_dialect, differs);
    [Theory, InlineData("rewritten"), InlineData("deleted")] public Task AReplayReturnsTheRecordedEndAfterTheChildsRowChanged(string change) => ChildWorkflowScenarios.AReplayReturnsTheRecordedEndAfterTheChildsRowChanged(_dialect, change);
    [Fact] public Task ACancelledChildsEndIsRecordedAndReplayedAfterItsResume() => ChildWorkflowScenarios.ACancelledChildsEndIsRecordedAndReplayedAfterItsResume(_dialect);
    [Theory, InlineData("error"), InlineData("dead-lettered"), InlineData("error-without-payload")] public Task AFailedChildsEndIsRecordedAndReplayed(string end) => ChildWorkflowScenarios.AFailedChildsEndIsRecordedAndReplayed(_dialect, end);
    [Theory, InlineData("native", "value"), InlineData("native", "error"), InlineData("portable", "value"), InlineData("portable", "error")] public Task ALegacyRowsEndReadsTheSameAfterTheSerializerChanges(string serializer, string end) => ChildWorkflowScenarios.ALegacyRowsEndReadsTheSameAfterTheSerializerChanges(_dialect, serializer, end);
    [Fact] public Task AnEndedChildInAParentPastItsDeadlineRecordsNothing() => ChildWorkflowScenarios.AnEndedChildInAParentPastItsDeadlineRecordsNothing(_dialect);
    [Theory, InlineData("cancel"), InlineData("deadline"), InlineData("token")] public Task AReplayOfARecordedWaitIsFencedByItsParent(string by) => ChildWorkflowScenarios.AReplayOfARecordedWaitIsFencedByItsParent(_dialect, by);
    [Theory, InlineData("token"), InlineData("cancel")] public Task AWaitWhoseParentLostItsTokenBeforeTheWriteRecordsNothing(string by) => ChildWorkflowScenarios.AWaitWhoseParentLostItsTokenBeforeTheWriteRecordsNothing(_dialect, by);
    [Fact] public Task ALostReplyOfTheWaitsWriteReturnsTheRecordedEnd() => ChildWorkflowScenarios.ALostReplyOfTheWaitsWriteReturnsTheRecordedEnd(_dialect);
    [Fact] public Task ARacersStepAtTheWaitsIdIsRefused() => ChildWorkflowScenarios.ARacersStepAtTheWaitsIdIsRefused(_dialect);
    [Theory, InlineData("caller"), InlineData("cancel"), InlineData("token"), InlineData("ended"), InlineData("deadline"), InlineData("deadline-token"), InlineData("deadline-cancelled")] public Task AWaitEndsOnItsCallersTokenOrItsParentsEndAndRecordsNothing(string by) => ChildWorkflowScenarios.AWaitEndsOnItsCallersTokenOrItsParentsEndAndRecordsNothing(_dialect, by);
    [Fact] public Task ALiveTransientIsRethrownUnrecordedAndTheRecoveryRecordsTheEnd() => ChildWorkflowScenarios.ALiveTransientIsRethrownUnrecordedAndTheRecoveryRecordsTheEnd(_dialect);
    [Fact] public Task AStaleLiveTransientIsIgnoredAndTheWaitGetsTheLaterEnd() => ChildWorkflowScenarios.AStaleLiveTransientIsIgnoredAndTheWaitGetsTheLaterEnd(_dialect);
    [Theory, InlineData("client"), InlineData("shared-instance"), InlineData("other-instance")] public Task AWaitOnAnotherIssuersHandleIsNotRecorded(string issuer) => ChildWorkflowScenarios.AWaitOnAnotherIssuersHandleIsNotRecorded(_dialect, issuer);
    [Fact] public Task ARetrieveAndAResultByIdInABodyAreRecorded() => ChildWorkflowScenarios.ARetrieveAndAResultByIdInABodyAreRecorded(_dialect);
    [Fact] public Task AWaitOutsideABodyOrInAStepIsNotRecorded() => ChildWorkflowScenarios.AWaitOutsideABodyOrInAStepIsNotRecorded(_dialect);
    [Theory, InlineData("step-at-wait"), InlineData("start-at-wait"), InlineData("other-target"), InlineData("wait-at-step"), InlineData("wait-at-start")] public Task AReplayThatMeetsAnotherOperationAtAWaitsIdIsRefused(string meets) => ChildWorkflowScenarios.AReplayThatMeetsAnotherOperationAtAWaitsIdIsRefused(_dialect, meets);
    [Theory, InlineData("reverse"), InlineData("when-all")] public Task WaitsTakeTheirIdsInTheirCallOrder(string how) => ChildWorkflowScenarios.WaitsTakeTheirIdsInTheirCallOrder(_dialect, how);
    [Theory, InlineData("live"), InlineData("attached"), InlineData("proxy")] public Task AMissingChildRowEndsARecordedWaitOnItsStartsHandle(string handle) => ChildWorkflowScenarios.AMissingChildRowEndsARecordedWaitOnItsStartsHandle(_dialect, handle);
    [Fact] public Task AWaitByIdOfAMissingRowKeepsPollingUntilTheRowComes() => ChildWorkflowScenarios.AWaitByIdOfAMissingRowKeepsPollingUntilTheRowComes(_dialect);
    [Theory, InlineData("default"), InlineData("portable")] public Task AProxyCallStartsItsChildAndGivesItsValueInEachReturnShape(string serializer) => ChildWorkflowScenarios.AProxyCallStartsItsChildAndGivesItsValueInEachReturnShape(_dialect, serializer);
    [Fact] public Task ProxyCallsInConcurrentFlowsTakeUnsplitPairsOfIds() => ChildWorkflowScenarios.ProxyCallsInConcurrentFlowsTakeUnsplitPairsOfIds(_dialect);
    [Fact] public Task AProxyCallsChildRunsOnceAcrossARestart() => ChildWorkflowScenarios.AProxyCallsChildRunsOnceAcrossARestart(_dialect);
    [Fact] public Task AProxyCallKeepsItsWaitsIdWhenItsStartIsRefused() => ChildWorkflowScenarios.AProxyCallKeepsItsWaitsIdWhenItsStartIsRefused(_dialect);
    [Theory, InlineData("async"), InlineData("at-once")] public Task AProxyCallFailsAsAHandlesWaitDoesBeforeAndAfterAReplay(string fails) => ChildWorkflowScenarios.AProxyCallFailsAsAHandlesWaitDoesBeforeAndAfterAReplay(_dialect, fails);
    [Fact] public Task AProxyCallInAStepIsRefused() => ChildWorkflowScenarios.AProxyCallInAStepIsRefused(_dialect);
    [Fact] public Task AProxyCallOutsideABodyOrThroughAnotherInstanceIsUnchanged() => ChildWorkflowScenarios.AProxyCallOutsideABodyOrThroughAnotherInstanceIsUnchanged(_dialect);
    [Fact] public Task AProxyCallsTokenIsItsCallersOnly() => ChildWorkflowScenarios.AProxyCallsTokenIsItsCallersOnly(_dialect);
    [Fact] public Task AStartAndAWaitSendTheSameKeyedStatementsWhateverTheParentsHistory() => ChildWorkflowScenarios.AStartAndAWaitSendTheSameKeyedStatementsWhateverTheParentsHistory(_dialect);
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
            () => new SqliteException("the database was locked after the commit", 5),
            (serializer, log) => new TrackingSqliteSystemDatabase(_fixture.ConnectionString, serializer, log));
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
    [Theory, InlineData("by-id"), InlineData("retrieved")] public Task AWaitOfABodyForItsOwnResultIsRefused(string how) => ChildWorkflowScenarios.AWaitOfABodyForItsOwnResultIsRefused(_dialect, how);
    [Fact] public Task ASelfWaitIsRefusedAgainOnTheReplay() => ChildWorkflowScenarios.ASelfWaitIsRefusedAgainOnTheReplay(_dialect);
    [Theory, InlineData("start"), InlineData("queued"), InlineData("proxy")] public Task AChildStartOfAWorkflowNamedLikeAWaitIsRefused(string how) => ChildWorkflowScenarios.AChildStartOfAWorkflowNamedLikeAWaitIsRefused(_dialect, how);
    [Fact] public Task AChildNamedLikeAWaitIsRefusedAgainOnTheReplay() => ChildWorkflowScenarios.AChildNamedLikeAWaitIsRefusedAgainOnTheReplay(_dialect);
    [Fact] public Task AWorkflowOrAStepNamedLikeAWaitRunsAsBeforeOutsideAChildStart() => ChildWorkflowScenarios.AWorkflowOrAStepNamedLikeAWaitRunsAsBeforeOutsideAChildStart(_dialect);
    [Fact] public Task AChildNamedLikeAWaitInAnotherCaseIsAnyChild() => ChildWorkflowScenarios.AChildNamedLikeAWaitInAnotherCaseIsAnyChild(_dialect);
    [Fact] public Task TheDatabaseRefusesAChildStartNamedLikeAWait() => ChildWorkflowScenarios.TheDatabaseRefusesAChildStartNamedLikeAWait(_dialect);
    [Fact] public Task AWaitsRecordStoresTheAwaitedRowsEndAsStored() => ChildWorkflowScenarios.AWaitsRecordStoresTheAwaitedRowsEndAsStored(_dialect);
    [Fact] public Task AStartBesideAHeldStepIsAChildStart() => ChildWorkflowScenarios.AStartBesideAHeldStepIsAChildStart(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task AStartThroughAnotherInstanceInABodyIsNotAChild() => ChildWorkflowScenarios.AStartThroughAnotherInstanceInABodyIsNotAChild(_dialect);
    [Fact] public Task ARefusalIsRecordedInTheParentRowsFormat() => ChildWorkflowScenarios.ARefusalIsRecordedInTheParentRowsFormat(_dialect);
    [Fact] public Task A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A024ParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A024ParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A024ParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Theory, InlineData("class"), InlineData("instance")] public Task AChildIdOfAnotherRegistrationIsARecordedRefusal(string differs) => ChildWorkflowScenarios.AChildIdOfAnotherRegistrationIsARecordedRefusal(_dialect, differs);
    [Theory, InlineData("rewritten"), InlineData("deleted")] public Task AReplayReturnsTheRecordedEndAfterTheChildsRowChanged(string change) => ChildWorkflowScenarios.AReplayReturnsTheRecordedEndAfterTheChildsRowChanged(_dialect, change);
    [Fact] public Task ACancelledChildsEndIsRecordedAndReplayedAfterItsResume() => ChildWorkflowScenarios.ACancelledChildsEndIsRecordedAndReplayedAfterItsResume(_dialect);
    [Theory, InlineData("error"), InlineData("dead-lettered"), InlineData("error-without-payload")] public Task AFailedChildsEndIsRecordedAndReplayed(string end) => ChildWorkflowScenarios.AFailedChildsEndIsRecordedAndReplayed(_dialect, end);
    [Theory, InlineData("native", "value"), InlineData("native", "error"), InlineData("portable", "value"), InlineData("portable", "error")] public Task ALegacyRowsEndReadsTheSameAfterTheSerializerChanges(string serializer, string end) => ChildWorkflowScenarios.ALegacyRowsEndReadsTheSameAfterTheSerializerChanges(_dialect, serializer, end);
    [Fact] public Task AnEndedChildInAParentPastItsDeadlineRecordsNothing() => ChildWorkflowScenarios.AnEndedChildInAParentPastItsDeadlineRecordsNothing(_dialect);
    [Theory, InlineData("cancel"), InlineData("deadline"), InlineData("token")] public Task AReplayOfARecordedWaitIsFencedByItsParent(string by) => ChildWorkflowScenarios.AReplayOfARecordedWaitIsFencedByItsParent(_dialect, by);
    [Theory, InlineData("token"), InlineData("cancel")] public Task AWaitWhoseParentLostItsTokenBeforeTheWriteRecordsNothing(string by) => ChildWorkflowScenarios.AWaitWhoseParentLostItsTokenBeforeTheWriteRecordsNothing(_dialect, by);
    [Fact] public Task ALostReplyOfTheWaitsWriteReturnsTheRecordedEnd() => ChildWorkflowScenarios.ALostReplyOfTheWaitsWriteReturnsTheRecordedEnd(_dialect);
    [Fact] public Task ARacersStepAtTheWaitsIdIsRefused() => ChildWorkflowScenarios.ARacersStepAtTheWaitsIdIsRefused(_dialect);
    [Theory, InlineData("caller"), InlineData("cancel"), InlineData("token"), InlineData("ended"), InlineData("deadline"), InlineData("deadline-token"), InlineData("deadline-cancelled")] public Task AWaitEndsOnItsCallersTokenOrItsParentsEndAndRecordsNothing(string by) => ChildWorkflowScenarios.AWaitEndsOnItsCallersTokenOrItsParentsEndAndRecordsNothing(_dialect, by);
    [Theory, InlineData("client"), InlineData("shared-instance"), InlineData("other-instance")] public Task AWaitOnAnotherIssuersHandleIsNotRecorded(string issuer) => ChildWorkflowScenarios.AWaitOnAnotherIssuersHandleIsNotRecorded(_dialect, issuer);
    [Fact] public Task ARetrieveAndAResultByIdInABodyAreRecorded() => ChildWorkflowScenarios.ARetrieveAndAResultByIdInABodyAreRecorded(_dialect);
    [Fact] public Task AWaitOutsideABodyOrInAStepIsNotRecorded() => ChildWorkflowScenarios.AWaitOutsideABodyOrInAStepIsNotRecorded(_dialect);
    [Theory, InlineData("step-at-wait"), InlineData("start-at-wait"), InlineData("other-target"), InlineData("wait-at-step"), InlineData("wait-at-start")] public Task AReplayThatMeetsAnotherOperationAtAWaitsIdIsRefused(string meets) => ChildWorkflowScenarios.AReplayThatMeetsAnotherOperationAtAWaitsIdIsRefused(_dialect, meets);
    [Theory, InlineData("reverse"), InlineData("when-all")] public Task WaitsTakeTheirIdsInTheirCallOrder(string how) => ChildWorkflowScenarios.WaitsTakeTheirIdsInTheirCallOrder(_dialect, how);
    [Theory, InlineData("live"), InlineData("attached"), InlineData("proxy")] public Task AMissingChildRowEndsARecordedWaitOnItsStartsHandle(string handle) => ChildWorkflowScenarios.AMissingChildRowEndsARecordedWaitOnItsStartsHandle(_dialect, handle);
    [Fact] public Task AWaitByIdOfAMissingRowKeepsPollingUntilTheRowComes() => ChildWorkflowScenarios.AWaitByIdOfAMissingRowKeepsPollingUntilTheRowComes(_dialect);
    [Theory, InlineData("default"), InlineData("portable")] public Task AProxyCallStartsItsChildAndGivesItsValueInEachReturnShape(string serializer) => ChildWorkflowScenarios.AProxyCallStartsItsChildAndGivesItsValueInEachReturnShape(_dialect, serializer);
    [Fact] public Task ProxyCallsInConcurrentFlowsTakeUnsplitPairsOfIds() => ChildWorkflowScenarios.ProxyCallsInConcurrentFlowsTakeUnsplitPairsOfIds(_dialect);
    [Fact] public Task AProxyCallsChildRunsOnceAcrossARestart() => ChildWorkflowScenarios.AProxyCallsChildRunsOnceAcrossARestart(_dialect);
    [Fact] public Task AProxyCallKeepsItsWaitsIdWhenItsStartIsRefused() => ChildWorkflowScenarios.AProxyCallKeepsItsWaitsIdWhenItsStartIsRefused(_dialect);
    [Theory, InlineData("async"), InlineData("at-once")] public Task AProxyCallFailsAsAHandlesWaitDoesBeforeAndAfterAReplay(string fails) => ChildWorkflowScenarios.AProxyCallFailsAsAHandlesWaitDoesBeforeAndAfterAReplay(_dialect, fails);
    [Fact] public Task AProxyCallInAStepIsRefused() => ChildWorkflowScenarios.AProxyCallInAStepIsRefused(_dialect);
    [Fact] public Task AProxyCallOutsideABodyOrThroughAnotherInstanceIsUnchanged() => ChildWorkflowScenarios.AProxyCallOutsideABodyOrThroughAnotherInstanceIsUnchanged(_dialect);
    [Fact] public Task AProxyCallsTokenIsItsCallersOnly() => ChildWorkflowScenarios.AProxyCallsTokenIsItsCallersOnly(_dialect);
    [Fact] public Task AStartAndAWaitSendTheSameKeyedStatementsWhateverTheParentsHistory() => ChildWorkflowScenarios.AStartAndAWaitSendTheSameKeyedStatementsWhateverTheParentsHistory(_dialect);
}
