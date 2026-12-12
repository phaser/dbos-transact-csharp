namespace Dbos.Transact.Database.Daos;

/// <summary>
/// Test seams inside a child start's transaction (<see cref="WorkflowDao.StartChildWorkflowAsync(Workflow.Internal.WorkflowStatusInternal, ChildStartParent, string, ChildStartSeams?, CancellationToken)" />):
/// before and after each insert attempt (with its number, from 1), and after both writes before the commit.
/// </summary>
internal sealed record ChildStartSeams(
    Func<CancellationToken, Task>? BeforeCommit,
    Func<int, CancellationToken, Task>? BeforeInsert,
    Func<int, CancellationToken, Task>? AfterInsert);
