namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown when workflow recovery is attempted but the maximum number of recovery attempts
/// have already been made.
/// </summary>
/// <remarks>
/// The execution that dead-letters a workflow knows its limit and reports it. A caller that finds the workflow
/// dead-lettered already (one that waits for its result, or a later start) does not: the workflow's row does not store
/// its limit. Then <see cref="IsMaxRetriesKnown" /> is false and <see cref="MaxRetries" /> is
/// <see cref="UnknownMaxRetries" />.
/// </remarks>
public sealed class DbosMaxRecoveryAttemptsExceededException : DbosException
{
    /// <summary>What <see cref="MaxRetries" /> returns when the limit is not known: -1, never a limit.</summary>
    public const int UnknownMaxRetries = -1;

    public string WorkflowId { get; }

    /// <summary>
    /// The limit the workflow exceeded when <see cref="IsMaxRetriesKnown" />; otherwise <see cref="UnknownMaxRetries" />
    /// (-1). Kept as an <see cref="int" /> for compatibility.
    /// </summary>
    public int MaxRetries { get; }

    /// <summary>
    /// Whether <see cref="MaxRetries" /> is the workflow's limit. False for a caller that found the workflow
    /// dead-lettered already.
    /// </summary>
    public bool IsMaxRetriesKnown { get; }

    public DbosMaxRecoveryAttemptsExceededException(string workflowId, int maxRetries)
        : base($"Workflow {workflowId} has been moved to the dead-letter queue after exceeding the maximum of {maxRetries} retries")
    {
        WorkflowId = workflowId;
        MaxRetries = maxRetries;
        IsMaxRetriesKnown = true;
    }

    /// <summary>For a workflow found dead-lettered by a caller that does not know its limit.</summary>
    public DbosMaxRecoveryAttemptsExceededException(string workflowId)
        : base($"Workflow {workflowId} has been moved to the dead-letter queue after exceeding its maximum number of retries")
    {
        WorkflowId = workflowId;
        MaxRetries = UnknownMaxRetries;
        IsMaxRetriesKnown = false;
    }
}
