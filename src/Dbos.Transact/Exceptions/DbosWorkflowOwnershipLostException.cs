namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown when an execution tries to record a step result or the workflow's outcome after it has lost the workflow:
/// recovery returned the workflow to a queue, and another execution has claimed it since. The stale execution stops
/// at that checkpoint and records nothing, so only the execution that owns the workflow writes its progress.
/// </summary>
public sealed class DbosWorkflowOwnershipLostException : DbosException
{
    public string WorkflowId { get; }

    public DbosWorkflowOwnershipLostException(string workflowId)
        : base($"Workflow {workflowId} is no longer owned by this execution; another execution has claimed it, so this one records nothing.")
    {
        WorkflowId = workflowId;
    }
}
