using Dbos.Transact.Workflow;

namespace Dbos.Transact.Database;

/// <summary>
/// Result returned by <c>SystemDatabase.InitWorkflowStatus</c>.
/// Port of Java's <c>WorkflowInitResult</c> record.
/// </summary>
public sealed record WorkflowInitResult(
    WorkflowState Status,
    long? DeadlineEpochMs,
    bool ShouldExecuteOnThisExecutor,
    string? Serialization)
{
    /// <summary>
    /// The owner token of the execution this call admitted (<c>owner_xid</c>), or null when it admitted none. The
    /// execution passes it with each step result and with its outcome; a write under a token the row no longer holds
    /// is refused with <see cref="Exceptions.DbosWorkflowOwnershipLostException" />.
    /// </summary>
    public string? OwnerXid { get; init; }
}
