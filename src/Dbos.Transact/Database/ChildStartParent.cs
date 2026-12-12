using Dbos.Transact.Json;

namespace Dbos.Transact.Database;

/// <summary>
/// The workflow a child start is recorded in: its ID, the function ID the start took, the owner token of the execution
/// that runs it and the serializer its operations are written with (the row's). Only the execution that owns the parent
/// starts its children: <c>WorkflowDao.StartChildWorkflowAsync</c> refuses a start without a token, and one whose token
/// the parent's row no longer holds.
/// </summary>
public sealed record ChildStartParent(string WorkflowId, int FunctionId, string OwnerXid, IDbosSerializer Serializer);
