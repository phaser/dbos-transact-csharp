using System.Data;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Database.Daos;

/// <summary>
/// Data-access methods for the <c>workflow_status</c> table.
/// Port of Java's <c>WorkflowDAO</c>. Dialect-specific SQL is provided by subclasses.
/// </summary>
public abstract class WorkflowDao
{
    /// <summary>
    /// Records a workflow's start with a new owner token, or reads the row already there. With
    /// <paramref name="isRecoveryRequest" /> or <paramref name="isDequeuedRequest" />, an existing PENDING row that holds
    /// no owner token is taken: this start's token is installed and one attempt counted. A PENDING row that holds a
    /// token is never taken, whatever the flags: its token, executor and attempts stay, and the result does not
    /// execute. The cutoff is attempts &gt; <paramref name="maxRetries" /> + 1, computed without overflow.
    /// </summary>
    public abstract Task<WorkflowInitResult> InitWorkflowStatusAsync(
        WorkflowStatusInternal initStatus,
        int maxRetries,
        bool isRecoveryRequest,
        bool isDequeuedRequest,
        CancellationToken ct = default);

    /// <summary>
    /// Records the workflow's output. With an <paramref name="ownerXid" />, only while the row is PENDING and still holds
    /// that owner token; otherwise throws <see cref="Exceptions.DbosWorkflowOwnershipLostException" />.
    /// </summary>
    public abstract Task RecordWorkflowOutputAsync(string workflowId, string? result, string? ownerXid, CancellationToken ct = default);

    /// <summary>
    /// Records the workflow's error. With an <paramref name="ownerXid" />, only while the row is PENDING and still holds
    /// that owner token; otherwise throws <see cref="Exceptions.DbosWorkflowOwnershipLostException" />.
    /// </summary>
    public abstract Task RecordWorkflowErrorAsync(string workflowId, string? errorPayload, string? ownerXid, CancellationToken ct = default);

    /// <summary>What a claimed start reads of its row: its state, owner token, attempts, deadline and serialization.</summary>
    public abstract Task<WorkflowClaim?> GetWorkflowClaimAsync(string workflowId, CancellationToken ct = default);

    /// <summary>
    /// Marks the workflow MAX_RECOVERY_ATTEMPTS_EXCEEDED, keeping its queue and clearing its owner, only while it is
    /// PENDING under <paramref name="ownerXid" />. Returns whether it did. Port of Java's
    /// <c>WorkflowDAO.deadLetterWorkflows</c>, guarded by the claim's token.
    /// </summary>
    public abstract Task<bool> DeadLetterOwnedWorkflowAsync(string workflowId, string ownerXid, CancellationToken ct = default);

    /// <summary>
    /// Cancels the workflow and clears its owner, only while it is PENDING under <paramref name="ownerXid" />. Returns
    /// whether it did. Port of Java's <c>WorkflowDAO.cancelOwnedWorkflow</c>.
    /// </summary>
    public abstract Task<bool> CancelOwnedWorkflowAsync(string workflowId, string ownerXid, CancellationToken ct = default);

    public abstract Task<WorkflowStatus?> GetWorkflowStatusAsync(string workflowId, CancellationToken ct = default);

    public abstract Task<string?> GetWorkflowSerializationAsync(string workflowId, CancellationToken ct = default);

    public abstract Task<string?> GetWorkflowInputsAsync(string workflowId, CancellationToken ct = default);

    public abstract Task<IReadOnlyList<WorkflowStatus>> ListWorkflowsAsync(ListWorkflowsInput input, CancellationToken ct = default);

    public abstract Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput input, CancellationToken ct = default);

    public abstract Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(IReadOnlyList<string> executorIds, string? appVersion, CancellationToken ct = default);

    public abstract Task RecordChildWorkflowAsync(
        IDbConnection connection,
        string workflowId,
        int functionId,
        string childWorkflowId,
        string? serialization,
        CancellationToken ct = default);

    public abstract Task<string?> CheckChildWorkflowAsync(string workflowId, int functionId, CancellationToken ct = default);

    /// <summary>
    /// Cancels the workflows that are PENDING, ENQUEUED or DELAYED, and clears their owner token, so an execution still
    /// running one of them can record nothing more.
    /// </summary>
    public abstract Task CancelWorkflowsAsync(IReadOnlyList<string> workflowIds, CancellationToken ct = default);

    public abstract Task ResumeWorkflowsAsync(IReadOnlyList<string> workflowIds, string? queueName, CancellationToken ct = default);

    public abstract Task DeleteWorkflowsAsync(IReadOnlyList<string> workflowIds, bool deleteChildren, CancellationToken ct = default);

    public abstract Task<string> ForkWorkflowAsync(string originalWorkflowId, int startStep, ForkOptions options, CancellationToken ct = default);

    public abstract Task TransitionDelayedWorkflowsAsync(CancellationToken ct = default);
}
