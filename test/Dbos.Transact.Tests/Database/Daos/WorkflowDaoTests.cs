using Dbos.Transact.Database;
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
