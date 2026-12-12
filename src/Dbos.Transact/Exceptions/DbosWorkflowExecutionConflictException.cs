namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown when DBOS detects two concurrent executions running under the same workflow ID.
/// All but one of the concurrent executions will be terminated by throwing this exception.
/// This exception should not be caught or otherwise handled.
/// </summary>
public sealed class DbosWorkflowExecutionConflictException : DbosException
{
    public string WorkflowId { get; }

    public DbosWorkflowExecutionConflictException(string workflowId)
        : base($"Conflicting workflow ID {workflowId}")
    {
        WorkflowId = workflowId;
    }

    /// <summary>
    /// A child start's race between two database statements (a row that kept its insert out was gone at every read):
    /// retried as a transient database error, and never recorded as the error of the workflow it ends, which stays
    /// PENDING for its recovery.
    /// </summary>
    internal bool IsTransient { get; init; }
}
