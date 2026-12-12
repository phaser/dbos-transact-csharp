using System.Data;
using Dbos.Transact.Exceptions;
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
    /// Starts a child workflow of <paramref name="parent" />, in one transaction (Java's <c>initWorkflowStatus</c> with a
    /// parent). In order:
    /// <list type="number">
    /// <item>The fence: the parent's row is locked, and with a <see cref="ChildStartParent.OwnerXid" /> it must be
    /// PENDING under that token, else <see cref="DbosWorkflowOwnershipLostException" /> and nothing is written. (A gone
    /// row: <see cref="DbosNonExistentWorkflowException" />.)</item>
    /// <item>The parent's operation at the start's function ID, when there is one (a replay, or a retry of this call):
    /// it must be a child start (a row with a child workflow ID) of the same workflow name, else
    /// <see cref="DbosUnexpectedStepException" /> and nothing is written. A recorded refusal is returned as it was
    /// recorded; else the recorded child, which this call runs only when its row is PENDING under this call's
    /// token.</item>
    /// <item>Else the child's row is inserted, unless a row is there (found). A found row is never changed: one of
    /// another name, class or instance, or a deduplication ID that another workflow holds on the queue, is a refusal; any
    /// other found row, whatever its status (also ERROR or dead-lettered) and whoever started it, is attached.</item>
    /// <item>The parent's operation is recorded: the child's workflow name, the child's ID, and for a refusal the
    /// refusal, serialized with the parent's serializer. A replay then gives the same answer, whatever happened to the
    /// child's row since.</item>
    /// </list>
    /// A child this call inserted names <paramref name="parent" /> as its parent; an attached row keeps the parent it
    /// had (or none), so the list by parent shows only the children a parent created. <paramref name="beforeCommit" />
    /// runs after both writes, before the commit (a test seam). A database fault before the commit leaves nothing; a
    /// retry with the same <paramref name="ownerXid" /> after a lost acknowledgement finds its own start.
    /// </summary>
    public async Task<ChildStartResult> StartChildWorkflowAsync(
        WorkflowStatusInternal initStatus,
        ChildStartParent parent,
        string ownerXid,
        Func<CancellationToken, Task>? beforeCommit,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(initStatus);
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentException.ThrowIfNullOrEmpty(ownerXid);

        await using var session = await BeginChildStartAsync(ct).ConfigureAwait(false);

        var parentRow = await session.LockParentAsync(parent.WorkflowId, ct).ConfigureAwait(false)
            ?? throw new DbosNonExistentWorkflowException(parent.WorkflowId);
        if (parent.OwnerXid is not null
            && (parentRow.OwnerXid != parent.OwnerXid || parentRow.Status != WorkflowState.Pending.ToDbString()))
            throw new DbosWorkflowOwnershipLostException(parent.WorkflowId);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recorded = await session.ReadOperationAsync(parent.WorkflowId, parent.FunctionId, ct).ConfigureAwait(false);
        var result = recorded is null
            ? await StartNewChildAsync(session, initStatus, parent, ownerXid, now, ct).ConfigureAwait(false)
            : await ReplayChildStartAsync(session, recorded, initStatus, parent, ownerXid, ct).ConfigureAwait(false);

        if (beforeCommit is not null)
            await beforeCommit(ct).ConfigureAwait(false);
        await session.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Opens a connection and the transaction of one child start, with the parent's row not yet locked. Virtual, so that
    /// a data access class written for an earlier version still builds: without it, a child start throws
    /// <see cref="NotSupportedException" />.
    /// </summary>
    protected virtual Task<ChildStartSession> BeginChildStartAsync(CancellationToken ct) =>
        throw new NotSupportedException($"{GetType().Name} does not support child workflow starts.");

    // The kinds named in a mismatch at a function ID whose recorded name is the same as the attempted one.
    internal const string ChildStartKind = "a child workflow start";
    internal const string StepKind = "a step";

    private static async Task<ChildStartResult> ReplayChildStartAsync(
        ChildStartSession session,
        ChildStartSession.OperationRow recorded,
        WorkflowStatusInternal initStatus,
        ChildStartParent parent,
        string ownerXid,
        CancellationToken ct)
    {
        if (recorded.ChildWorkflowId is null)
            throw new DbosUnexpectedStepException(parent.WorkflowId, parent.FunctionId,
                $"{initStatus.WorkflowName} ({ChildStartKind})", $"{recorded.FunctionName} ({StepKind})");
        if (!string.Equals(recorded.FunctionName, initStatus.WorkflowName, StringComparison.Ordinal))
            throw new DbosUnexpectedStepException(parent.WorkflowId, parent.FunctionId, initStatus.WorkflowName, recorded.FunctionName);

        if (recorded.Error is not null)
            return new ChildStartResult(recorded.ChildWorkflowId, null, null, null, false)
            {
                RecordedRefusal = recorded.Error,
                RecordedRefusalSerialization = recorded.Serialization,
            };

        // The recorded child, whatever its row says now; this call runs it only when the row is its own (a retry after a
        // lost acknowledgement): a replay in a new execution has a new token.
        var child = await session.ReadChildAsync(recorded.ChildWorkflowId, ct).ConfigureAwait(false);
        return ResultFor(recorded.ChildWorkflowId, child, ownerXid);
    }

    private static async Task<ChildStartResult> StartNewChildAsync(
        ChildStartSession session,
        WorkflowStatusInternal initStatus,
        ChildStartParent parent,
        string ownerXid,
        long now,
        CancellationToken ct)
    {
        var childId = initStatus.WorkflowId;
        var inserted = await session.TryInsertChildAsync(initStatus, ownerXid, now, ct).ConfigureAwait(false);
        var child = await session.ReadChildAsync(childId, ct).ConfigureAwait(false);

        Exception? refusal = null;
        if (child is null)
        {
            // Nothing was inserted and no row has the ID: the queue's deduplication ID is another workflow's.
            refusal = new DbosQueueDuplicatedException(
                childId, initStatus.QueueName ?? string.Empty, initStatus.DeduplicationId ?? string.Empty);
        }
        else if (!inserted)
        {
            refusal = RegistrationConflict(initStatus, child);
        }

        var operation = new StepResult(parent.WorkflowId, parent.FunctionId, initStatus.WorkflowName,
            Error: refusal is null ? null : parent.Serializer.SerializeException(refusal),
            ChildWorkflowId: childId,
            Serialization: parent.Serializer.Name);
        await session.InsertOperationAsync(operation, now, ct).ConfigureAwait(false);

        return refusal is not null
            ? new ChildStartResult(childId, null, null, null, false) { Refusal = refusal }
            : ResultFor(childId, child, ownerXid);
    }

    // A found row of another registration: as a top-level start refuses it (same messages).
    private static DbosConflictingWorkflowException? RegistrationConflict(
        WorkflowStatusInternal initStatus, ChildStartSession.ChildRow found)
    {
        if (found.WorkflowName != initStatus.WorkflowName)
            return new DbosConflictingWorkflowException(initStatus.WorkflowId,
                $"Workflow already exists with function name '{found.WorkflowName}' but '{initStatus.WorkflowName}' was requested.");
        if (found.ClassName != initStatus.ClassName)
            return new DbosConflictingWorkflowException(initStatus.WorkflowId,
                $"Workflow already exists with class name '{found.ClassName}' but '{initStatus.ClassName}' was requested.");
        if ((found.InstanceName ?? string.Empty) != (initStatus.InstanceName ?? string.Empty))
            return new DbosConflictingWorkflowException(initStatus.WorkflowId,
                $"Workflow already exists with config name '{found.InstanceName}' but '{initStatus.InstanceName}' was requested.");
        return null;
    }

    private static ChildStartResult ResultFor(string childId, ChildStartSession.ChildRow? child, string ownerXid)
    {
        if (child is null)
            return new ChildStartResult(childId, null, null, null, false);
        var status = WorkflowStateExtensions.ParseDbStatus(child.Status);
        var runs = status == WorkflowState.Pending && child.OwnerXid == ownerXid;
        return new ChildStartResult(childId, status, child.DeadlineEpochMs, child.Serialization, runs)
        {
            OwnerXid = runs ? ownerXid : null,
        };
    }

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
