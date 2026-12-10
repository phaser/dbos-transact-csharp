using Dbos.Transact.Workflow;

namespace Dbos.Transact.Database.Daos;

/// <summary>
/// Data-access methods for the <c>workflow_queues</c> table.
/// Port of Java's <c>QueuesDAO</c>. Dialect-specific SQL is provided by subclasses.
/// </summary>
public abstract class QueuesDao
{
    public abstract Task<bool> ClearQueueAssignmentAsync(string workflowId, CancellationToken ct = default);

    public abstract Task<IReadOnlyList<string>> GetQueuePartitionsAsync(string queueName, CancellationToken ct = default);

    /// <summary>
    /// Claims ENQUEUED workflows of <paramref name="queue" /> for <paramref name="executorId" /> within the queue's
    /// limits, and returns their IDs. Each claimed row becomes PENDING with <paramref name="ownerXid" /> as its owner
    /// token and one more recovery attempt, in the same statement that takes it, so the execution that holds the token
    /// is the one that may start it. Only rows of <paramref name="appVersion" /> or of none; when
    /// <paramref name="workflows" /> is not null, only rows whose <c>name</c>, <c>class_name</c> and <c>config_name</c>
    /// equal one key's components (each compared on its own, a NULL column as ""); and when
    /// <paramref name="serializations" /> is not null, only rows recorded with one of them or with none. Both filters
    /// apply before the limit: a row this executor cannot run or read stays ENQUEUED, keeps its attempts and takes no
    /// concurrency slot. Port of Java's <c>QueuesDAO.startQueuedWorkflows</c>, with the two filters added.
    /// </summary>
    public abstract Task<IReadOnlyList<string>> GetAndStartQueuedWorkflowsAsync(
        Queue queue,
        string executorId,
        string? appVersion,
        string? partitionKey,
        string ownerXid,
        IReadOnlyCollection<WorkflowKey>? workflows,
        IReadOnlyCollection<string>? serializations,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the PENDING workflows of <paramref name="executorIds" /> to their queues in one statement, and returns
    /// their IDs: status ENQUEUED, owner token cleared, start time cleared, and the queue kept, or
    /// <paramref name="recoveryQueueName" /> for a workflow that had none. Only rows of
    /// <paramref name="appVersion" /> when it is not null, every version otherwise. A row in any other state is left as
    /// it is. Port of Java's <c>QueuesDAO.reenqueueForRecovery</c>.
    /// </summary>
    public abstract Task<IReadOnlyList<string>> ReenqueueForRecoveryAsync(
        IReadOnlyList<string> executorIds,
        string? appVersion,
        string recoveryQueueName,
        CancellationToken ct = default);
}
