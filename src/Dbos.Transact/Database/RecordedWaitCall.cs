using Dbos.Transact.Json;

namespace Dbos.Transact.Database;

/// <summary>
/// One recorded wait in a workflow body (issue #109): what <see cref="SystemDatabase.AwaitRecordedEndAsync" /> needs.
/// </summary>
/// <param name="ParentWorkflowId">The workflow whose body waits.</param>
/// <param name="FunctionId">The function ID the wait took (synchronously, at its call).</param>
/// <param name="OwnerXid">
/// The body's owner token: the parent's fence. Never empty: <see cref="SystemDatabase.AwaitRecordedEndAsync" /> refuses a
/// call without one, as a child start does.
/// </param>
/// <param name="DeadlineEpochMs">The body's stored deadline, on <see cref="SystemDatabase.Clock" />.</param>
/// <param name="AwaitedWorkflowId">The awaited workflow.</param>
/// <param name="Serializer">The configured serializer: it reads an awaited row stored without a serialization.</param>
/// <param name="Live">
/// The awaited workflow's task when this instance runs it: a wake-up only, consumed once. When it faults with the
/// transient <see cref="Exceptions.DbosWorkflowExecutionConflictException" /> while the awaited row is still PENDING
/// under <paramref name="AdmissionToken" />, the wait rethrows it unrecorded.
/// </param>
/// <param name="AdmissionToken">The owner token under which this instance admitted the awaited workflow.</param>
/// <param name="MissingIsAnEnd">
/// Whether a missing awaited row ends the wait (<see cref="Exceptions.DbosNonExistentWorkflowException" />, recorded):
/// only for a handle that a child start gave, whose row is known to exist. Every other wait keeps polling.
/// </param>
internal sealed record RecordedWaitCall(
    string ParentWorkflowId,
    int FunctionId,
    string OwnerXid,
    long? DeadlineEpochMs,
    string AwaitedWorkflowId,
    IDbosSerializer Serializer,
    Task? Live,
    string? AdmissionToken,
    bool MissingIsAnEnd);
