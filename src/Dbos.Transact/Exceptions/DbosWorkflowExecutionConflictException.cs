namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown for one of two causes. Inside a workflow (its body, or a step of it), let it out: do not catch it.
/// <list type="number">
/// <item>DBOS detects two concurrent executions running under the same workflow ID. All but one of the concurrent
/// executions will be terminated by throwing this exception.</item>
/// <item>A child start (<c>StartWorkflowAsync</c> in a workflow body) could not tell which row kept its child's insert
/// out: the row was gone at every read, past the database retries (a race between two database statements;
/// <see cref="WorkflowId" /> is the child's ID). Nothing is recorded at the start's function ID. The workflow that lets
/// the exception out is not ended by it: no error is recorded, a step that awaits a handle that throws it records
/// nothing and does not retry, and the workflow stays PENDING until the next recovery of its executor (at the
/// executor's next launch, or a recovery request); nothing runs it again before that. The recovery replays it to the
/// same start, which then tries again. Its in-process handle (the one <c>StartWorkflowAsync</c> returned) stays faulted
/// with this exception; a new wait by the workflow's ID (<c>GetResultAsync(workflowId)</c>, <c>RetrieveWorkflow</c>)
/// follows it through the recovery, and needs the caller's own limit (a cancellation token), as it waits for as long as
/// no recovery happens. Each recovery that admits the workflow counts an attempt, and past its maximum recovery
/// attempts the workflow is dead-lettered (<see cref="DbosMaxRecoveryAttemptsExceededException" />), so a race that
/// keeps coming back cannot replay it for ever.</item>
/// </list>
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
