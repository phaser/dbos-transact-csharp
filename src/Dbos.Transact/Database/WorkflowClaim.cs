using Dbos.Transact.Workflow;

namespace Dbos.Transact.Database;

/// <summary>
/// The parts of a workflow row that a claimed start decides on: whether the row is still PENDING under the claim's
/// owner token, how many attempts it has used, its deadline, and the serialization of its inputs and checkpoints.
/// </summary>
public sealed record WorkflowClaim(
    WorkflowState Status,
    string? OwnerXid,
    int RecoveryAttempts,
    long? DeadlineEpochMs,
    string? Serialization);
