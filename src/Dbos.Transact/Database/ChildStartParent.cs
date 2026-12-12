using Dbos.Transact.Json;

namespace Dbos.Transact.Database;

/// <summary>
/// The workflow a child start is recorded in: its ID, the function ID the start took, the owner token of the execution
/// that runs it (null: not checked, as for a step result) and the serializer its operations are written with (the row's).
/// </summary>
public sealed record ChildStartParent(string WorkflowId, int FunctionId, string? OwnerXid, IDbosSerializer Serializer);
