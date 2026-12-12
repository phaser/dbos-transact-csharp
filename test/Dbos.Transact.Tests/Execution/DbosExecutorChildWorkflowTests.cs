using System.Collections.Concurrent;
using Dbos.Transact.Context;
using Dbos.Transact.Database;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Execution;

// Child workflows, part 1: a workflow started from a workflow body is recorded in its parent (issue #107). The start
// path lives in DbosExecutor; its tests are here, apart from DbosExecutorTests, because each runs whole processes
// (launch, kill, relaunch under the same executor ID) on both dialects.

// ── Test workflow types ───────────────────────────────────────────────────────

#pragma warning disable CA1812 // proxied/instantiated via reflection
file static class ChildNames
{
    public const string Child = "child";
    public const string OtherChild = "other-child";
    public const string Parent = "parent";

    // Fixed class names, so rows written by hand (as 0.2.x wrote them) name the same registrations.
    public const string ChildClass = "child-test-children";
    public const string ParentClass = "child-test-parent";
}

// How often each workflow body was entered, by workflow ID, across all the processes of one test.
file sealed class ChildCounters
{
    private readonly ConcurrentDictionary<string, int> _entries = new();

    public void Enter(string workflowId) => _entries.AddOrUpdate(workflowId, 1, (_, n) => n + 1);

    public int Entries(string workflowId) => _entries.TryGetValue(workflowId, out var n) ? n : 0;
}

file interface IChildHost
{
    Task<int> ChildAsync(int n);

    Task<int> OtherChildAsync(int n);
}

[WorkflowClassName(ChildNames.ChildClass)]
file sealed class ChildHost(ChildCounters counters) : IChildHost
{
    // Ten times its input; a negative input fails the child. Asynchronous, so its failure is the task's: a body that
    // throws before it returns a task reaches its caller wrapped in a TargetInvocationException (as on main).
    [Workflow(Name = ChildNames.Child)]
    public async Task<int> ChildAsync(int n)
    {
        counters.Enter(DbosContext.GetWorkflowId()!);
        await Task.CompletedTask;
        if (n < 0)
            throw new InvalidOperationException($"the child refuses {n}");
        return n * 10;
    }

    [Workflow(Name = ChildNames.OtherChild)]
    public Task<int> OtherChildAsync(int n)
    {
        counters.Enter(DbosContext.GetWorkflowId()!);
        return Task.FromResult(n);
    }
}

file interface IChildTestSteps
{
    [Step]
    Task<int> AddOneAsync(int value);

    // A step that has the child workflow's name: only the kind of the recorded operation tells the two apart.
    [Step(Name = ChildNames.Child)]
    Task<int> NamedLikeTheChildAsync(int value);

    // A step whose body starts a workflow (decision D1 is not in this part: today's behaviour stays).
    [Step]
    Task<string> StartFromAStepAsync(int value);
}

file sealed class ParentContext
{
    public Dbos Dbos { get; set; } = null!;
    public IChildTestSteps Steps { get; set; } = null!;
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
}

file interface IParentHost
{
    Task<string> ParentAsync(int n);
}

// The parent's body is the test's: each process of a test can give its own (the same code, or a changed one).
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

// One process: a Dbos instance with the test's workflows, launched under an executor ID.
file sealed class ChildProcess(Dbos dbos, ParentContext context, ChildTestSteps steps, SystemDatabase database) : IAsyncDisposable
{
    public Dbos Dbos { get; } = dbos;
    public ParentContext Context { get; } = context;
    public ChildTestSteps Steps { get; } = steps;
    public SystemDatabase Database { get; } = database;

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
        Dbos dbos, int n, StartWorkflowOptions? options = null, string name = ChildNames.Child) =>
        dbos.StartWorkflowAsync<int>(name, ChildNames.ChildClass, null, [n], options);

    private static Task<WorkflowHandle<string>> StartParent(Dbos dbos, int n = 1, string? workflowId = null) =>
        dbos.StartWorkflowAsync<string>(
            ChildNames.Parent, ChildNames.ParentClass, null, [n],
            workflowId is null ? null : new StartWorkflowOptions(workflowId));

    private static async Task<ChildProcess> LaunchAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task<string>> parentBody,
        Action<SystemDatabase>? configure = null,
        params Queue[] queues)
    {
        SystemDatabase? database = null;
        var dbos = dialect.NewBuilder()
            .WithOptions(o => o with { ExecutorId = executorId, Migrate = false })
            .UseSystemDatabase(serializer =>
            {
                database = dialect.NewDatabase(serializer);
                configure?.Invoke(database);
                return database;
            })
            .Build();
        var context = new ParentContext { Dbos = dbos };
        var steps = new ChildTestSteps(context);
        context.Steps = dbos.RegisterProxy<IChildTestSteps>(steps);
        dbos.RegisterProxy<IChildHost>(new ChildHost(counters));
        dbos.RegisterProxy<IParentHost>(new ParentHost(parentBody, context));
        foreach (var queue in queues)
            dbos.RegisterQueue(queue);
        await dbos.LaunchAsync();
        return new ChildProcess(dbos, context, steps, database!);
    }

    // Runs a parent in a first process that the test then kills, and returns its ID: the parent's body runs until it
    // has done what the test needs (it signals `reached`), then waits for a release that never comes.
    private static async Task<string> RunAndKillAsync(
        ChildWorkflowDialect dialect,
        string executorId,
        ChildCounters counters,
        Func<ParentContext, int, Task> untilHeld,
        Action<SystemDatabase>? configure = null)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var dying = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            await untilHeld(c, n);
            reached.TrySetResult();
            return await never.Task;
        }, configure);
        var parent = await StartParent(dying.Dbos);
        await reached.Task.WaitAsync(Wait);
        var status = await dying.Dbos.GetWorkflowStatusAsync(parent.WorkflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        return parent.WorkflowId;
        // The process dies here (disposed with the parent's body held): its row stays PENDING for the next launch.
    }

    private static Task<IReadOnlyList<WorkflowStatus>> ChildrenOf(Dbos dbos, string parentId, int? limit = null, int? offset = null, bool? sortDesc = null) =>
        dbos.ListWorkflowsAsync(new ListWorkflowsInput
        {
            ParentWorkflowId = [parentId],
            Limit = limit,
            Offset = offset,
            SortDesc = sortDesc,
        });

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

    // ── C2: replay ────────────────────────────────────────────────────────────

    // A replay of the parent after a restart reads its recorded start: it gets the same child and starts no second one.
    public static async Task AReplayAfterARestartAttachesToTheRecordedChild(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, n) =>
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

    // A start that fails inside its transaction, before the commit, leaves neither the child's row nor the parent's
    // record; the replay then starts the child, once.
    public static async Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var faulted = false;
        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, n) =>
        {
            try
            {
                await StartChild(c.Dbos, n);
            }
            catch (ChildStartFault)
            {
                faulted = true;
            }
        }, configure: db => db.ChildStartBeforeCommit = _ => throw new ChildStartFault());
        var childId = $"{parentId}-0";

        Assert.True(faulted);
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

    // The same failure, read in the process that saw it: nothing of the start is in the database.
    public static async Task AStartThatFailsBeforeItsCommitWritesNothing(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            try
            {
                await StartChild(c.Dbos, n);
                outcome.TrySetResult("started");
            }
            catch (ChildStartFault)
            {
                outcome.TrySetResult("faulted");
            }
            return "done";
        }, configure: db => db.ChildStartBeforeCommit = _ => throw new ChildStartFault());

        var parent = await StartParent(process.Dbos);

        Assert.Equal("faulted", await outcome.Task.WaitAsync(Wait));
        Assert.Equal("done", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Null(await process.Dbos.GetWorkflowStatusAsync($"{parent.WorkflowId}-0"));
        Assert.Empty(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
        Assert.Equal(0, counters.Entries($"{parent.WorkflowId}-0"));
    }

    // DC-6: the start commits, and its acknowledgement is lost (a retryable fault after the commit). The retry finds
    // the parent's operation that its own token wrote, and launches the child that it committed: once.
    public static async Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        var faults = 0;
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        }, configure: db => db.ChildStartAfterCommit = _ =>
            Interlocked.Increment(ref faults) == 1 ? throw dialect.RetryableFault() : Task.CompletedTask);

        var parent = await StartParent(process.Dbos, 5);
        var childId = $"{parent.WorkflowId}-0";

        Assert.Equal($"{childId}=50", await parent.GetResultAsync().WaitAsync(Wait));
        Assert.Equal(2, Volatile.Read(ref faults)); // the fault after the first commit, then the retry's clean pass
        Assert.Equal(1, counters.Entries(childId));
        var child = await process.Dbos.GetWorkflowStatusAsync(childId);
        Assert.Equal((WorkflowState.Success, parent.WorkflowId), (child!.Status, child.ParentWorkflowId));
        Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId));
    }

    // ── C8: a stale parent ────────────────────────────────────────────────────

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

    // ── DC-3: the recorded operation's kind and name ──────────────────────────

    // A replay that starts another workflow where the first run started a child is refused, and starts nothing.
    public static async Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, n) => await StartChild(c.Dbos, n));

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
        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, n) => await c.Steps.NamedLikeTheChildAsync(n));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => StartChild(c.Dbos, n));
            return $"refused at {refused.StepId}";
        });

        Assert.Equal("refused at 0", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync($"{parentId}-0"));
        Assert.Empty(await ChildrenOf(restarted.Dbos, parentId));
    }

    // A replay that runs a step where the first run started a child of the same name is refused, before the step body.
    public static async Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, n) => await StartChild(c.Dbos, n));

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => c.Steps.NamedLikeTheChildAsync(n));
            return $"refused at {refused.StepId}";
        });

        Assert.Equal("refused at 0", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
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

        var parentId = await RunAndKillAsync(dialect, executorId, counters, async (c, _) => await StartThree(c));
        await using var restarted = await LaunchAsync(dialect, executorId, counters, (c, _) => StartThree(c));

        var ids = Enumerable.Range(0, 3).Select(i => givenIds ? $"{prefix}-{i}" : $"{parentId}-{i}").ToList();
        Assert.Equal(string.Join(",", ids.Select((id, i) => $"{id}={i * 10}")),
            await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.All(ids, id => Assert.Equal(1, counters.Entries(id)));
        Assert.Equal(ids, (await restarted.Dbos.ListWorkflowStepsAsync(parentId)).Select(s => s.ChildWorkflowId));
        Assert.Equal(3, (await ChildrenOf(restarted.Dbos, parentId)).Count);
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
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var dying = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
            {
                var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                    () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
                firstRefusal = refused.WorkflowId;
                reached.TrySetResult();
                return await never.Task;
            });
            var taken = await StartChild(dying.Dbos, 7, new StartWorkflowOptions(takenId), ChildNames.OtherChild);
            Assert.Equal(7, await taken.GetResultAsync().WaitAsync(Wait));

            parentId = (await StartParent(dying.Dbos)).WorkflowId;
            await reached.Task.WaitAsync(Wait);

            var step = Assert.Single(await dying.Dbos.ListWorkflowStepsAsync(parentId));
            Assert.Equal((0, ChildNames.Child), (step.FunctionId, step.FunctionName));
            Assert.NotNull(step.Error);
            var row = await dying.Dbos.GetWorkflowStatusAsync(takenId);
            Assert.Equal((ChildNames.OtherChild, (string?)null), (row!.WorkflowName, row.ParentWorkflowId));
        }
        Assert.Equal(takenId, firstRefusal);

        // The row that caused the refusal goes away: a start that is not replayed would now succeed.
        await dialect.Execute("DELETE FROM {T}workflow_status WHERE workflow_uuid = @Id", [("Id", takenId)]);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosConflictingWorkflowException>(
                () => StartChild(c.Dbos, n, new StartWorkflowOptions(takenId)));
            return $"refused {refused.WorkflowId}";
        });

        Assert.Equal($"refused {takenId}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync(takenId));
        Assert.Equal(1, counters.Entries(takenId)); // the one run of the workflow that took the ID, before
    }

    // A start refused by a deduplication ID that another workflow holds is recorded; after the holder is dead-lettered
    // (which frees its deduplication ID) the replay still gets the refusal and starts nothing.
    public static async Task ADeduplicationRefusalIsReplayedAfterItsHolderIsDeadLettered(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        // No process registers this queue, so its workflows stay ENQUEUED.
        var heldQueue = NewId("held-queue");
        var deduplicationId = NewId("dedup");
        var holderId = NewId("holder");
        var options = new StartWorkflowOptions { QueueName = heldQueue, DeduplicationId = deduplicationId };
        string? firstRefusal = null;
        string parentId;
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var never = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var dying = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
            {
                var refused = await Assert.ThrowsAsync<DbosQueueDuplicatedException>(() => StartChild(c.Dbos, n, options));
                firstRefusal = $"{refused.QueueName}/{refused.DeduplicationId}";
                reached.TrySetResult();
                return await never.Task;
            });
            await StartChild(dying.Dbos, 1, options with { WorkflowId = holderId });

            parentId = (await StartParent(dying.Dbos)).WorkflowId;
            await reached.Task.WaitAsync(Wait);

            Assert.NotNull(Assert.Single(await dying.Dbos.ListWorkflowStepsAsync(parentId)).Error);
        }
        Assert.Equal($"{heldQueue}/{deduplicationId}", firstRefusal);

        // The holder is dead-lettered, as a claim past its attempts does it: its deduplication ID is freed.
        await dialect.Execute(
            "UPDATE {T}workflow_status SET status = 'MAX_RECOVERY_ATTEMPTS_EXCEEDED', deduplication_id = NULL WHERE workflow_uuid = @Id",
            [("Id", holderId)]);

        await using var restarted = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var refused = await Assert.ThrowsAsync<DbosQueueDuplicatedException>(() => StartChild(c.Dbos, n, options));
            return $"refused {refused.QueueName}/{refused.DeduplicationId}";
        });

        Assert.Equal($"refused {heldQueue}/{deduplicationId}", await restarted.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Null(await restarted.Dbos.GetWorkflowStatusAsync($"{parentId}-0"));
        Assert.Empty(await ChildrenOf(restarted.Dbos, parentId));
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

    // ── D1 is not in this part: a start from a step keeps today's behaviour ───

    // A start from inside a step starts an unrelated workflow: it takes no function ID of the parent, records nothing in
    // it, and the workflow names no parent.
    public static async Task AStartFromAStepKeepsTodaysBehaviour(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, n) =>
        {
            var before = await c.Steps.AddOneAsync(n);
            var started = await c.Steps.StartFromAStepAsync(before);
            await c.Steps.AddOneAsync(before);
            return started;
        });

        var parent = await StartParent(process.Dbos, 1);
        var startedId = await parent.GetResultAsync().WaitAsync(Wait);

        Assert.True(Guid.TryParse(startedId, out _), startedId);
        Assert.Equal(20, await process.Dbos.GetResultAsync<int>(startedId).WaitAsync(Wait));
        Assert.Null((await process.Dbos.GetWorkflowStatusAsync(startedId))!.ParentWorkflowId);
        var steps = await process.Dbos.ListWorkflowStepsAsync(parent.WorkflowId);
        Assert.Equal([0, 1, 2], steps.Select(s => s.FunctionId));
        Assert.All(steps, s => Assert.Null(s.ChildWorkflowId));
        Assert.Empty(await ChildrenOf(process.Dbos, parent.WorkflowId));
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

    // ── DC-9: rows that 0.2.x wrote ───────────────────────────────────────────

    // A 0.2.x parent whose body started a workflow (which took no function ID then) and then ran a step: its step is at
    // function ID 0. Recovered by this version, the body's start takes function ID 0, finds the step there, and is
    // refused with the typed mismatch, before anything is written.
    public static async Task A02xParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = NewId("v02-parent");
        var oldChildId = Guid.NewGuid().ToString();
        DbosUnexpectedStepException? refused = null;
        await Write02xParentAsync(dialect, executorId, parentId, oldChildId, withStepAtZero: true);

        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            refused = await Assert.ThrowsAsync<DbosUnexpectedStepException>(() => StartChild(c.Dbos, n));
            return "refused";
        });

        Assert.Equal("refused", await process.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal((0, ChildNames.Child, nameof(IChildTestSteps.AddOneAsync)), (refused!.StepId, refused.AttemptedName, refused.RecordedName));
        Assert.Null(await process.Dbos.GetWorkflowStatusAsync($"{parentId}-0"));
        Assert.Single(await process.Dbos.ListWorkflowStepsAsync(parentId));
    }

    // The same parent, stopped before its step was recorded: nothing is at function ID 0, so this version's start
    // takes it and starts a second child beside the one 0.2.x started. This is the known limit of a shifted slot that
    // the upgrade rule (README, "Known limits") names: drain such work, or run it on its old version.
    public static async Task A02xParentStoppedBeforeItsStepStartsASecondChild(ChildWorkflowDialect dialect)
    {
        var executorId = NewExecutorId();
        var counters = new ChildCounters();
        var parentId = NewId("v02-parent");
        var oldChildId = Guid.NewGuid().ToString();
        await Write02xParentAsync(dialect, executorId, parentId, oldChildId, withStepAtZero: false);

        await using var process = await LaunchAsync(dialect, executorId, counters, async (c, n) =>
        {
            var child = await StartChild(c.Dbos, n);
            return $"{child.WorkflowId}={await child.GetResultAsync()}";
        });

        Assert.Equal($"{parentId}-0=10", await process.Dbos.GetResultAsync<string>(parentId).WaitAsync(Wait));
        Assert.Equal(1, counters.Entries($"{parentId}-0"));
        Assert.NotNull(await process.Dbos.GetWorkflowStatusAsync(oldChildId));
    }

    // The rows a 0.2.x executor leaves for a parent whose body started a workflow and was running when its process
    // stopped: the parent PENDING under that execution's owner token; the started workflow with no parent; with
    // withStepAtZero, the body's next step recorded at function ID 0 (a start took none). Its schema is this one: no
    // migration came with child workflows.
    private static async Task Write02xParentAsync(
        ChildWorkflowDialect dialect, string executorId, string parentId, string oldChildId, bool withStepAtZero)
    {
        var serializer = DbosJsonSerializer.Instance;
        const string insertStatus = """
            INSERT INTO {T}workflow_status (
                workflow_uuid, status, name, class_name, inputs, executor_id, recovery_attempts, owner_xid, serialization,
                created_at, updated_at)
            VALUES (@Id, @Status, @Name, @Class, @Inputs, @ExecutorId, 1, @Owner, @Serialization, @Now, @Now)
            """;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await dialect.Execute(insertStatus, [
            ("Id", oldChildId), ("Status", "SUCCESS"), ("Name", ChildNames.Child), ("Class", ChildNames.ChildClass),
            ("Inputs", serializer.Serialize(new object?[] { 1 })), ("ExecutorId", executorId), ("Owner", null),
            ("Serialization", serializer.Name), ("Now", now)]);
        await dialect.Execute(insertStatus, [
            ("Id", parentId), ("Status", "PENDING"), ("Name", ChildNames.Parent), ("Class", ChildNames.ParentClass),
            ("Inputs", serializer.Serialize(new object?[] { 1 })), ("ExecutorId", executorId), ("Owner", "a-0.2.x-execution"),
            ("Serialization", serializer.Name), ("Now", now)]);
        if (withStepAtZero)
            await dialect.Execute("""
                INSERT INTO {T}operation_outputs (workflow_uuid, function_id, function_name, output, serialization)
                VALUES (@Id, 0, @Name, @Output, @Serialization)
                """, [("Id", parentId), ("Name", nameof(IChildTestSteps.AddOneAsync)), ("Output", serializer.Serialize(2)), ("Serialization", serializer.Name)]);
    }

    // ── DC-13 / N4: the list by parent is paged, with a unique order ──────────

    // Children listed by their parent in pages: every child once, also when several have the same created_at (the
    // workflow ID breaks the tie, in the list's direction); rows with different created_at keep that order.
    public static async Task TheListByParentIsPagedInAUniqueOrder(ChildWorkflowDialect dialect)
    {
        var counters = new ChildCounters();
        await using var process = await LaunchAsync(dialect, NewExecutorId(), counters, async (c, _) =>
        {
            var handles = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => StartChild(c.Dbos, i)));
            await Task.WhenAll(handles.Select(h => h.GetResultAsync()));
            return "started";
        });
        var parent = await StartParent(process.Dbos);
        Assert.Equal("started", await parent.GetResultAsync().WaitAsync(Wait));
        var ids = Enumerable.Range(0, 5).Select(i => $"{parent.WorkflowId}-{i}").ToList();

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
        var ascending = ids.Order(StringComparer.Ordinal).ToList();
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

// ── Dialects ──────────────────────────────────────────────────────────────────

// What a scenario needs of a dialect: a builder, a system database it can give seams to, plain SQL on its tables
// ("{T}" stands for the schema's prefix), and a fault that its retry takes.
internal sealed record ChildWorkflowDialect(
    Func<DbosBuilder> NewBuilder,
    Func<IDbosSerializer, SystemDatabase> NewDatabase,
    Func<string, (string Name, object? Value)[], Task> Execute,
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
            () => Dbos.Builder("dbos-child-pg-test"),
            serializer => new PostgresSystemDatabase(_fixture.ConnectionString, Schema, serializer),
            async (sql, parameters) =>
            {
                await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(sql.Replace("{T}", $"\"{Schema}\".", StringComparison.Ordinal), connection);
                foreach (var (name, value) in parameters)
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            },
            () => new PostgresException("the connection was lost after the commit", "ERROR", "ERROR", "08006"));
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
    [Fact] public Task AReplayAfterARestartAttachesToTheRecordedChild() => ChildWorkflowScenarios.AReplayAfterARestartAttachesToTheRecordedChild(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitWritesNothing() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitWritesNothing(_dialect);
    [Fact] public Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce() => ChildWorkflowScenarios.ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(_dialect);
    [Fact] public Task AStartOfAParentThatLostItsOwnershipWritesNothing() => ChildWorkflowScenarios.AStartOfAParentThatLostItsOwnershipWritesNothing(_dialect);
    [Fact] public Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(_dialect);
    [Fact] public Task AReplayThatStartsAChildWhereAStepRanIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAChildWhereAStepRanIsRefused(_dialect);
    [Fact] public Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused() => ChildWorkflowScenarios.AReplayThatRunsAStepWhereAChildWasStartedIsRefused(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Fact] public Task AConflictingChildIdIsARecordedRefusal() => ChildWorkflowScenarios.AConflictingChildIdIsARecordedRefusal(_dialect);
    [Fact] public Task ADeduplicationRefusalIsReplayedAfterItsHolderIsDeadLettered() => ChildWorkflowScenarios.ADeduplicationRefusalIsReplayedAfterItsHolderIsDeadLettered(_dialect);
    [Fact] public Task AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait() => ChildWorkflowScenarios.AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait(_dialect);
    [Fact] public Task AChildOfAnotherParentIsAttachedNotAdopted() => ChildWorkflowScenarios.AChildOfAnotherParentIsAttachedNotAdopted(_dialect);
    [Fact] public Task AStartFromAStepKeepsTodaysBehaviour() => ChildWorkflowScenarios.AStartFromAStepKeepsTodaysBehaviour(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task A02xParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A02xParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A02xParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A02xParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
}

public sealed class SqliteDbosExecutorChildWorkflowTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);
    private readonly ChildWorkflowDialect _dialect;

    public SqliteDbosExecutorChildWorkflowTests()
    {
        _dialect = new ChildWorkflowDialect(
            () => Dbos.Builder("dbos-child-sqlite-test"),
            serializer => new SqliteSystemDatabase(_fixture.ConnectionString, serializer),
            async (sql, parameters) =>
            {
                await using var connection = new SqliteConnection(_fixture.ConnectionString);
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = sql.Replace("{T}", string.Empty, StringComparison.Ordinal);
                foreach (var (name, value) in parameters)
                    command.Parameters.AddWithValue("@" + name, value ?? DBNull.Value);
                await command.ExecuteNonQueryAsync();
            },
            () => new SqliteException("the database was locked after the commit", 5));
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
    [Fact] public Task AReplayAfterARestartAttachesToTheRecordedChild() => ChildWorkflowScenarios.AReplayAfterARestartAttachesToTheRecordedChild(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitLeavesNeitherRowAndRunsOnceOnReplay(_dialect);
    [Fact] public Task AStartThatFailsBeforeItsCommitWritesNothing() => ChildWorkflowScenarios.AStartThatFailsBeforeItsCommitWritesNothing(_dialect);
    [Fact] public Task ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce() => ChildWorkflowScenarios.ARetryAfterALostAcknowledgementLaunchesItsCommittedChildOnce(_dialect);
    [Fact] public Task AStartOfAParentThatLostItsOwnershipWritesNothing() => ChildWorkflowScenarios.AStartOfAParentThatLostItsOwnershipWritesNothing(_dialect);
    [Fact] public Task AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAnotherWorkflowAtTheSlotIsRefused(_dialect);
    [Fact] public Task AReplayThatStartsAChildWhereAStepRanIsRefused() => ChildWorkflowScenarios.AReplayThatStartsAChildWhereAStepRanIsRefused(_dialect);
    [Fact] public Task AReplayThatRunsAStepWhereAChildWasStartedIsRefused() => ChildWorkflowScenarios.AReplayThatRunsAStepWhereAChildWasStartedIsRefused(_dialect);
    [Theory, InlineData(true), InlineData(false)] public Task SiblingsOfOneNameReplayToTheirOwnChildren(bool givenIds) => ChildWorkflowScenarios.SiblingsOfOneNameReplayToTheirOwnChildren(_dialect, givenIds);
    [Fact] public Task AConflictingChildIdIsARecordedRefusal() => ChildWorkflowScenarios.AConflictingChildIdIsARecordedRefusal(_dialect);
    [Fact] public Task ADeduplicationRefusalIsReplayedAfterItsHolderIsDeadLettered() => ChildWorkflowScenarios.ADeduplicationRefusalIsReplayedAfterItsHolderIsDeadLettered(_dialect);
    [Fact] public Task AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait() => ChildWorkflowScenarios.AFailedOrDeadLetteredChildIsAttachedAndItsEndComesAtTheWait(_dialect);
    [Fact] public Task AChildOfAnotherParentIsAttachedNotAdopted() => ChildWorkflowScenarios.AChildOfAnotherParentIsAttachedNotAdopted(_dialect);
    [Fact] public Task AStartFromAStepKeepsTodaysBehaviour() => ChildWorkflowScenarios.AStartFromAStepKeepsTodaysBehaviour(_dialect);
    [Fact] public Task AStartOutsideAWorkflowNamesNoParent() => ChildWorkflowScenarios.AStartOutsideAWorkflowNamesNoParent(_dialect);
    [Fact] public Task A02xParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts() => ChildWorkflowScenarios.A02xParentWhoseStepIsAtTheShiftedSlotIsRefusedBeforeAnyChildStarts(_dialect);
    [Fact] public Task A02xParentStoppedBeforeItsStepStartsASecondChild() => ChildWorkflowScenarios.A02xParentStoppedBeforeItsStepStartsASecondChild(_dialect);
    [Fact] public Task TheListByParentIsPagedInAUniqueOrder() => ChildWorkflowScenarios.TheListByParentIsPagedInAUniqueOrder(_dialect);
}
