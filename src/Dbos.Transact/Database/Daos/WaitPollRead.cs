namespace Dbos.Transact.Database.Daos;

/// <summary>
/// What one poll of a recorded wait reads, in one statement (issue #109): the parent's fence (its status and owner
/// token; a null status when its row is gone), left-joined to the awaited workflow's row (a null
/// <see cref="ChildStatus" /> when that row is gone).
/// </summary>
public sealed record WaitPollRead(
    string? ParentStatus,
    string? ParentOwnerXid,
    string? ChildStatus = null,
    string? ChildOutput = null,
    string? ChildError = null,
    string? ChildSerialization = null,
    string? ChildOwnerXid = null);
