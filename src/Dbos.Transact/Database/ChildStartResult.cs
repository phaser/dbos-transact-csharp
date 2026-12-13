using Dbos.Transact.Workflow;

namespace Dbos.Transact.Database;

/// <summary>
/// What a child start found or did, as <c>WorkflowDao.StartChildWorkflowAsync</c> returns it. Exactly one of three:
/// a refusal (<see cref="Refusal" /> new, or <see cref="RecordedRefusal" /> from an earlier start at the same function
/// ID); a child this call inserted and runs (<see cref="ShouldExecuteOnThisExecutor" />, under <see cref="OwnerXid" />);
/// or a child someone else runs or ran, which the caller only waits for.
/// </summary>
/// <param name="ChildWorkflowId">The child's ID: the recorded one on a replay.</param>
/// <param name="Status">The child's status; null for a refusal, or when the recorded child's row is gone.</param>
/// <param name="DeadlineEpochMs">The child's deadline, as its row holds it.</param>
/// <param name="Serialization">The child's serialization, as its row holds it.</param>
/// <param name="ShouldExecuteOnThisExecutor">
/// The child's row is PENDING under this call's owner token: the caller runs its body. Also true for a retry of this
/// call that finds its own committed start (a lost acknowledgement).
/// </param>
public sealed record ChildStartResult(
    string ChildWorkflowId,
    WorkflowState? Status,
    long? DeadlineEpochMs,
    string? Serialization,
    bool ShouldExecuteOnThisExecutor)
{
    /// <summary>The owner token the child runs under when this call runs it; otherwise null.</summary>
    public string? OwnerXid { get; init; }

    /// <summary>The refusal this call recorded at the parent's function ID; the caller throws it.</summary>
    public Exception? Refusal { get; init; }

    /// <summary>A refusal an earlier start recorded at the same function ID, as it was serialized.</summary>
    public string? RecordedRefusal { get; init; }

    /// <summary>
    /// What the earlier start recorded beside its refusal, in the same serialization: for a deduplication refusal, the
    /// refused call's queue name and deduplication ID (a list of two strings), so that its replay throws them whatever
    /// the replaying call passes.
    /// </summary>
    public string? RecordedRefusalOutput { get; init; }

    /// <summary>The serialization <see cref="RecordedRefusal" /> was written with.</summary>
    public string? RecordedRefusalSerialization { get; init; }
}
