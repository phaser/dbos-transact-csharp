namespace Dbos.Transact.Database.Daos;

/// <summary>
/// What a recorded wait reads at its function ID, in one statement (issue #109): the parent's fence (its status and
/// owner token; a null status when its row is gone) and the operation recorded there, if any.
/// </summary>
public sealed record WaitRecordRead(
    string? ParentStatus,
    string? ParentOwnerXid,
    bool Found,
    string? FunctionName = null,
    string? Output = null,
    string? Error = null,
    string? ChildWorkflowId = null,
    string? Serialization = null);
