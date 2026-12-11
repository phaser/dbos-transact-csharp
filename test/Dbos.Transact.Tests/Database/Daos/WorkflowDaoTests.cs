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
