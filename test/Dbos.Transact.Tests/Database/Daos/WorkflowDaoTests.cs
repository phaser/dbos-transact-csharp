using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Database.Daos;

// The cases each dialect's WorkflowDao runs (SqliteWorkflowDaoTests, PostgresWorkflowDaoTests).
// setStoredState writes a workflow's status column as the product stores it: WorkflowState.ToDbString().
internal static class WorkflowDaoTests
{
    // A filter by one state lists exactly the workflows in that state.
    public static async Task AFilterByOneStateListsExactlyItsWorkflows(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        await SeedAsync(db, setStoredState);

        Assert.Equal(["pending-1", "pending-2"], await ListIdsAsync(db, [WorkflowState.Pending]));
    }

    // A filter by two states lists the workflows of both.
    public static async Task AFilterByTwoStatesListsTheWorkflowsOfBoth(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        await SeedAsync(db, setStoredState);

        Assert.Equal(["error-1", "success-1"], await ListIdsAsync(db, [WorkflowState.Success, WorkflowState.Error]));
    }

    // MaxRecoveryAttemptsExceeded is stored as MAX_RECOVERY_ATTEMPTS_EXCEEDED: the two spellings differ the most.
    public static async Task AFilterByMaxRecoveryAttemptsExceededListsItsWorkflow(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        await SeedAsync(db, setStoredState);

        Assert.Equal(["max-recovery-1"], await ListIdsAsync(db, [WorkflowState.MaxRecoveryAttemptsExceeded]));
    }

    // No state filter lists every workflow.
    public static async Task NoStateFilterListsEveryWorkflow(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        await SeedAsync(db, setStoredState);

        Assert.Equal(
            ["cancelled-1", "error-1", "max-recovery-1", "pending-1", "pending-2", "success-1"],
            await ListIdsAsync(db, null));
    }

    // The fields AFilterKeepsOnlyTheMatchingWorkflow covers: WorkflowName, applied before #94, and the fields #94 found ignored.
    public static readonly string[] FilterFields =
    [
        "WorkflowName", "ApplicationVersion", "ExecutorIds", "ClassName", "InstanceName", "AuthenticatedUser",
        "WorkflowIdPrefix", "QueueName", "QueuesOnly", "ForkedFrom", "ParentWorkflowId", "WasForkedFrom", "HasParent",
    ];

    // Two workflows differ in one field; a filter on that field lists only the one it asks for.
    // setColumn writes one column of a workflow's row.
    public static async Task AFilterKeepsOnlyTheMatchingWorkflow(SystemDatabase db, Func<string, string, object?, Task> setColumn, string field)
    {
        await db.InitWorkflowStatusAsync(Pending("match-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.InitWorkflowStatusAsync(Pending("other-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);

        var empty = new ListWorkflowsInput();
        (string? column, object? match, object? other, ListWorkflowsInput input) = field switch
        {
            "WorkflowName" => ((string?)"name", (object?)"n1", (object?)"n2", empty with { WorkflowName = ["n1"] }),
            "ApplicationVersion" => ("application_version", "v1", "v2", empty with { ApplicationVersion = ["v1"] }),
            "ExecutorIds" => ("executor_id", "e1", "e2", empty with { ExecutorIds = ["e1"] }),
            "ClassName" => ("class_name", "C1", "C2", empty with { ClassName = "C1" }),
            "InstanceName" => ("config_name", "i1", "i2", empty with { InstanceName = "i1" }),
            "AuthenticatedUser" => ("authenticated_user", "u1", "u2", empty with { AuthenticatedUser = ["u1"] }),
            "WorkflowIdPrefix" => (null, null, null, empty with { WorkflowIdPrefix = ["match-"] }),
            "QueueName" => ("queue_name", "q1", "q2", empty with { QueueName = ["q1"] }),
            "QueuesOnly" => ("queue_name", "q1", null, empty with { QueuesOnly = true }),
            "ForkedFrom" => ("forked_from", "f1", "f2", empty with { ForkedFrom = ["f1"] }),
            "ParentWorkflowId" => ("parent_workflow_id", "p1", "p2", empty with { ParentWorkflowId = ["p1"] }),
            "WasForkedFrom" => ("was_forked_from", true, false, empty with { WasForkedFrom = true }),
            "HasParent" => ("parent_workflow_id", "p1", null, empty with { HasParent = true }),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };
        if (column is not null)
        {
            await setColumn("match-1", column, match);
            await setColumn("other-1", column, other);
        }

        Assert.Equal(["match-1"], await ListIdsWhereAsync(db, input));
    }

    // A workflow ID prefix is a literal: %, _ and \ in it match themselves, not LIKE's wildcards or its escape, and it
    // matches case-sensitively on both backends (SQLite's LIKE folds ASCII case).
    public static async Task AWorkflowIdPrefixMatchesPercentUnderscoreAndBackslashLiterally(SystemDatabase db)
    {
        foreach (var id in new[] { "a%b-1", "A%b-1", "axb-1", "a_c-1", "ayc-1", @"a\d-1", "ad-1" })
            await db.InitWorkflowStatusAsync(Pending(id), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);

        Assert.Equal(["a%b-1"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { WorkflowIdPrefix = ["a%b"] }));
        Assert.Equal(["a_c-1"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { WorkflowIdPrefix = ["a_c"] }));
        Assert.Equal([@"a\d-1"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { WorkflowIdPrefix = [@"a\d"] }));
        Assert.Equal(["a%b-1", "a_c-1"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { WorkflowIdPrefix = ["a%", "a_"] }));
        Assert.Equal(["A%b-1"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { WorkflowIdPrefix = ["A%b"] }));
    }

    // QueuesOnly with no state filter keeps only queued workflows in an active state, as dbos-transact-java does.
    public static async Task QueuesOnlyKeepsTheActiveQueuedWorkflows(SystemDatabase db, Func<string, string, object?, Task> setColumn)
    {
        foreach (var (id, queue, state) in new[] { ("queued-active", "q1", "PENDING"), ("queued-done", "q1", "SUCCESS"), ("not-queued", (string?)null, "PENDING") })
        {
            await db.InitWorkflowStatusAsync(Pending(id), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            await setColumn(id, "queue_name", queue);
            await setColumn(id, "status", state);
        }

        Assert.Equal(["queued-active"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { QueuesOnly = true }));
        Assert.Equal(["queued-done"], await ListIdsWhereAsync(db, new ListWorkflowsInput() with { QueuesOnly = true, Status = [WorkflowState.Success] }));
    }

    // An empty list is no filter, as for WorkflowIds and WorkflowName.
    public static async Task EmptyFilterListsFilterNothing(SystemDatabase db)
    {
        await db.InitWorkflowStatusAsync(Pending("one-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.InitWorkflowStatusAsync(Pending("two-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);

        var input = new ListWorkflowsInput() with
        {
            ApplicationVersion = [],
            ExecutorIds = [],
            AuthenticatedUser = [],
            WorkflowIdPrefix = [],
            QueueName = [],
            ForkedFrom = [],
            ParentWorkflowId = [],
        };
        Assert.Equal(["one-1", "two-1"], await ListIdsWhereAsync(db, input));
    }

    // LoadOutput false lists no output and no error; null (the default) and true list both. A list never carries the
    // input (Input is not filled from the stored inputs), whatever LoadInput says.
    public static async Task LoadOutputDecidesWhetherOutputAndErrorAreListed(SystemDatabase db, Func<string, string, object?, Task> setColumn)
    {
        await db.InitWorkflowStatusAsync(Pending("done-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.InitWorkflowStatusAsync(Pending("failed-1"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await setColumn("done-1", "inputs", "[1]");
        await setColumn("done-1", "output", "\"the result\"");
        await setColumn("failed-1", "error", "the error");

        foreach (bool? loadOutput in new bool?[] { null, true })
        {
            var listed = await ListByIdAsync(db, new ListWorkflowsInput() with { LoadOutput = loadOutput });
            Assert.Equal("\"the result\"", listed["done-1"].Output);
            Assert.Equal("the error", listed["failed-1"].Error?.SerializedError);
        }

        foreach (bool? loadInput in new bool?[] { null, true, false })
        {
            var listed = await ListByIdAsync(db, new ListWorkflowsInput() with { LoadInput = loadInput, LoadOutput = false });
            Assert.All(listed.Values, w =>
            {
                Assert.Null(w.Input);
                Assert.Null(w.Output);
                Assert.Null(w.Error);
            });
        }
    }

    private static async Task<Dictionary<string, WorkflowStatus>> ListByIdAsync(SystemDatabase db, ListWorkflowsInput input) =>
        (await db.ListWorkflowsAsync(input)).ToDictionary(w => w.WorkflowId!, StringComparer.Ordinal);

    private static async Task<List<string>> ListIdsWhereAsync(SystemDatabase db, ListWorkflowsInput input) =>
        (await db.ListWorkflowsAsync(input)).Select(w => w.WorkflowId!).Order(StringComparer.Ordinal).ToList();

    // A recorded wait's read (issue #109): the parent's fence, and the operation at the function ID when there is one.
    public static async Task AWaitRecordReadGivesTheParentsFenceAndTheOperationAtItsId(SystemDatabase db, WorkflowDao dao)
    {
        Assert.Equal(new WaitRecordRead(null, null, false), await dao.ReadWaitRecordAsync("parent", 0));

        var token = (await db.InitWorkflowStatusAsync(Pending("parent"), 100, false, false)).OwnerXid!;
        Assert.Equal(new WaitRecordRead("PENDING", token, false), await dao.ReadWaitRecordAsync("parent", 0));

        var record = new StepResult("parent", 0, "DBOS.getResult", Output: "out", ChildWorkflowId: "child", Serialization: "codec");
        Assert.True(await dao.InsertWaitRecordAsync(record, token, 1, 2));

        Assert.Equal(new WaitRecordRead("PENDING", token, true, "DBOS.getResult", "out", null, "child", "codec"),
            await dao.ReadWaitRecordAsync("parent", 0));
        Assert.Equal(new WaitRecordRead("PENDING", token, false), await dao.ReadWaitRecordAsync("parent", 1));
    }

    // A recorded wait's poll (issue #109): the parent's fence, left-joined to the awaited row, which may be missing.
    public static async Task AWaitPollGivesTheParentsFenceAndTheAwaitedRow(SystemDatabase db, WorkflowDao dao)
    {
        Assert.Equal(new WaitPollRead(null, null), await dao.ReadWaitPollAsync("parent", "child"));

        var token = (await db.InitWorkflowStatusAsync(Pending("parent"), 100, false, false)).OwnerXid;
        Assert.Equal(new WaitPollRead("PENDING", token), await dao.ReadWaitPollAsync("parent", "child"));

        var childToken = (await db.InitWorkflowStatusAsync(Pending("child") with { Serialization = "codec" }, 100, false, false)).OwnerXid;
        Assert.Equal(new WaitPollRead("PENDING", token, "PENDING", null, null, "codec", childToken),
            await dao.ReadWaitPollAsync("parent", "child"));

        await db.RecordWorkflowOutputAsync("child", "out", childToken);
        var ended = await dao.ReadWaitPollAsync("parent", "child");
        Assert.Equal(("PENDING", token, "SUCCESS", "out", null, "codec"),
            (ended.ParentStatus, ended.ParentOwnerXid, ended.ChildStatus, ended.ChildOutput, ended.ChildError, ended.ChildSerialization));
    }

    // A recorded wait is inserted only while its parent is PENDING under the wait's token, and only once: the first
    // write stays. An empty token is refused before any statement, as a child start refuses one.
    public static async Task AWaitRecordIsInsertedOnlyUnderItsParentsFenceAndOnlyOnce(
        SystemDatabase db, WorkflowDao dao, Func<string, WorkflowState, Task> setStoredState)
    {
        var token = (await db.InitWorkflowStatusAsync(Pending("parent"), 100, false, false)).OwnerXid!;
        StepResult Wait(int id, string output) => new("parent", id, "DBOS.getResult", Output: output, ChildWorkflowId: "child");

        Assert.False(await dao.InsertWaitRecordAsync(Wait(0, "first"), "a-later-execution", 1, 2));
        Assert.False((await dao.ReadWaitRecordAsync("parent", 0)).Found);

        Assert.True(await dao.InsertWaitRecordAsync(Wait(0, "first"), token, 1, 2));
        Assert.False(await dao.InsertWaitRecordAsync(Wait(0, "second"), token, 1, 2));
        Assert.Equal("first", (await dao.ReadWaitRecordAsync("parent", 0)).Output);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => dao.InsertWaitRecordAsync(Wait(1, "untokened"), null!, 1, 2));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => dao.InsertWaitRecordAsync(Wait(1, "untokened"), "", 1, 2));
        Assert.False((await dao.ReadWaitRecordAsync("parent", 1)).Found);

        await setStoredState("parent", WorkflowState.Cancelled);
        Assert.False(await dao.InsertWaitRecordAsync(Wait(2, "late"), token, 1, 2));
        Assert.False((await dao.ReadWaitRecordAsync("parent", 2)).Found);
    }

    // #125 (E127-5): a resume moves a CANCELLED row only, to ENQUEUED on the queue it names. A row in any other state
    // keeps its status and its queue: PENDING with or without an owner token, ENQUEUED, DELAYED, and every end.
    public static async Task AResumeMovesOnlyACancelledRow(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        await db.InitWorkflowStatusAsync(Pending("direct-owned"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        (string Id, WorkflowState State)[] queued =
        [
            ("pending-no-token", WorkflowState.Pending),
            ("enqueued", WorkflowState.Enqueued),
            ("delayed", WorkflowState.Delayed),
            ("success", WorkflowState.Success),
            ("error", WorkflowState.Error),
            ("max-recovery", WorkflowState.MaxRecoveryAttemptsExceeded),
            ("cancelled", WorkflowState.Cancelled),
        ];
        foreach (var (id, state) in queued)
        {
            await db.InitWorkflowStatusAsync(Pending(id) with { QueueName = "home" }, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            await setStoredState(id, state);
        }

        await db.ResumeWorkflowsAsync(["direct-owned", .. queued.Select(q => q.Id)], queueName: "elsewhere");

        var direct = await db.GetWorkflowClaimAsync("direct-owned");
        Assert.Equal(WorkflowState.Pending, direct!.Status);
        Assert.NotNull(direct.OwnerXid);
        Assert.Null((await db.GetWorkflowStatusAsync("direct-owned"))!.QueueName);
        foreach (var (id, state) in queued)
        {
            var row = (await db.GetWorkflowStatusAsync(id))!;
            var expected = state == WorkflowState.Cancelled ? (WorkflowState.Enqueued, "elsewhere") : (state, "home");
            Assert.Equal((id, expected.Item1, expected.Item2), (id, row.Status, row.QueueName));
        }
    }

    // #125 (E127-3): a resume keeps the deduplication ID. On a queue where another workflow holds the same ID, the
    // statement fails and changes no row: each workflow it named stays CANCELLED on its own queue, and can be resumed
    // without that queue.
    public static async Task AResumeThatMeetsADeduplicationIdOnTheNamedQueueChangesNoRow(SystemDatabase db)
    {
        await db.InitWorkflowStatusAsync(Pending("dedup-first") with { QueueName = "first", DeduplicationId = "dedup" }, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.InitWorkflowStatusAsync(Pending("dedup-second") with { QueueName = "second", DeduplicationId = "dedup" }, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.InitWorkflowStatusAsync(Pending("direct"), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.CancelWorkflowsAsync(["dedup-first", "direct"]);

        await Assert.ThrowsAnyAsync<Exception>(() => db.ResumeWorkflowsAsync(["dedup-first", "direct"], queueName: "second"));

        var first = (await db.GetWorkflowStatusAsync("dedup-first"))!;
        var direct = (await db.GetWorkflowStatusAsync("direct"))!;
        Assert.Equal((WorkflowState.Cancelled, "first"), (first.Status, first.QueueName));
        Assert.Equal((WorkflowState.Cancelled, (string?)null), (direct.Status, direct.QueueName));
        Assert.Equal((WorkflowState.Enqueued, "second"), ((await db.GetWorkflowStatusAsync("dedup-second"))!.Status, (await db.GetWorkflowStatusAsync("dedup-second"))!.QueueName));

        await db.ResumeWorkflowsAsync(["dedup-first"], queueName: null);
        first = (await db.GetWorkflowStatusAsync("dedup-first"))!;
        Assert.Equal((WorkflowState.Enqueued, "first"), (first.Status, first.QueueName));
    }

    private static async Task SeedAsync(SystemDatabase db, Func<string, WorkflowState, Task> setStoredState)
    {
        (string Id, WorkflowState State)[] workflows =
        [
            ("pending-1", WorkflowState.Pending),
            ("pending-2", WorkflowState.Pending),
            ("success-1", WorkflowState.Success),
            ("error-1", WorkflowState.Error),
            ("max-recovery-1", WorkflowState.MaxRecoveryAttemptsExceeded),
            ("cancelled-1", WorkflowState.Cancelled),
        ];
        foreach (var (id, state) in workflows)
        {
            await db.InitWorkflowStatusAsync(Pending(id), maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            await setStoredState(id, state);
        }
    }

    private static async Task<List<string>> ListIdsAsync(SystemDatabase db, IReadOnlyList<WorkflowState>? states)
    {
        var listed = await db.ListWorkflowsAsync(new ListWorkflowsInput() with { Status = states });
        return listed.Select(w => w.WorkflowId!).Order(StringComparer.Ordinal).ToList();
    }

    private static WorkflowStatusInternal Pending(string id) => new(
        WorkflowId: id,
        WorkflowName: "StatusFilterWorkflow",
        ClassName: "StatusFilterClass",
        InstanceName: null,
        QueueName: null,
        DeduplicationId: null,
        Priority: null,
        QueuePartitionKey: null,
        Delay: null,
        AuthenticatedUser: null,
        AssumedRole: null,
        AuthenticatedRoles: null,
        Inputs: null,
        ExecutorId: "test-exec",
        AppVersion: null,
        AppId: null,
        Timeout: null,
        Deadline: null,
        ParentWorkflowId: null,
        Serialization: null);
}
