using Dbos.Transact.Database;
using Dbos.Transact.Json;

namespace Dbos.Transact.Workflow.Internal;

/// <summary>
/// <see cref="WorkflowHandle{T}"/> that resolves by polling the system database.
/// Port of Java's <c>WorkflowHandleDBPoll</c>.
/// </summary>
public sealed class WorkflowHandleDbPoll<T> : WorkflowHandle<T>
{
    private readonly SystemDatabase _db;
    private readonly IDbosSerializer _serializer;

    public WorkflowHandleDbPoll(SystemDatabase db, IDbosSerializer serializer, string workflowId)
    {
        _db = db;
        _serializer = serializer;
        WorkflowId = workflowId;
    }

    public override string WorkflowId { get; }

    /// <summary>
    /// The executor that issued this handle: in a body that it runs (not in a step), a wait is recorded (issue #109).
    /// Null for a client's handle.
    /// </summary>
    internal Execution.DbosExecutor? Issuer { get; init; }

    /// <summary>Whether a child start gave this handle: the workflow's row is known to exist.</summary>
    internal bool FromChildStart { get; init; }

    /// <summary>
    /// The workflow's result. In a body that the issuing executor runs, a recorded wait (issue #109): it takes the body's
    /// next function ID at this call and records the end; elsewhere the database is polled, as before.
    /// </summary>
    public override Task<T> GetResultAsync(CancellationToken ct = default) =>
        Issuer?.TryAwaitRecorded<T>(WorkflowId, null, null, FromChildStart, ct)
        ?? _db.AwaitWorkflowResultAsync<T>(WorkflowId, _serializer, ct);

    public override Task<WorkflowStatus?> GetStatusAsync(CancellationToken ct = default) =>
        _db.GetWorkflowStatusAsync(WorkflowId, ct);
}
