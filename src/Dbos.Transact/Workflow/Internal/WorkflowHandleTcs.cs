using Dbos.Transact.Database;

namespace Dbos.Transact.Workflow.Internal;

/// <summary>
/// <see cref="WorkflowHandle{T}"/> backed by a <see cref="TaskCompletionSource{T}"/>.
/// Used when the executor holds a live in-process reference to the running workflow.
/// Port of Java's <c>WorkflowHandleFuture</c>.
/// </summary>
public sealed class WorkflowHandleTcs<T> : WorkflowHandle<T>
{
    private readonly TaskCompletionSource<T> _tcs;
    private readonly SystemDatabase? _db;

    public WorkflowHandleTcs(string workflowId, TaskCompletionSource<T> tcs, SystemDatabase? db = null)
    {
        WorkflowId = workflowId;
        _tcs = tcs;
        _db = db;
    }

    public override string WorkflowId { get; }

    /// <summary>
    /// The executor that issued this handle: in a body that it runs (not in a step), a wait is recorded (issue #109).
    /// </summary>
    internal Execution.DbosExecutor? Issuer { get; init; }

    /// <summary>The owner token under which the issuer admitted the workflow that this handle runs.</summary>
    internal string? AdmissionToken { get; init; }

    /// <summary>Whether a child start gave this handle: the workflow's row is known to exist.</summary>
    internal bool FromChildStart { get; init; }

    /// <summary>The running workflow's task.</summary>
    internal Task<T> Live => _tcs.Task;

    /// <summary>
    /// The workflow's result. In a body that the issuing executor runs, a recorded wait (issue #109): it takes the body's
    /// next function ID at this call and gives the durable end from the workflow's row, recorded; elsewhere the running
    /// workflow's task, as before.
    /// </summary>
    public override Task<T> GetResultAsync(CancellationToken ct = default) =>
        Issuer?.TryAwaitRecorded<T>(WorkflowId, _tcs.Task, AdmissionToken, FromChildStart, ct) ?? _tcs.Task.WaitAsync(ct);

    public override Task<WorkflowStatus?> GetStatusAsync(CancellationToken ct = default) =>
        _db?.GetWorkflowStatusAsync(WorkflowId, ct) ?? Task.FromResult<WorkflowStatus?>(null);
}
