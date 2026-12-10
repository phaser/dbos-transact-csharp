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

    public abstract Task<IReadOnlyList<string>> GetAndStartQueuedWorkflowsAsync(
        Queue queue,
        string executorId,
        string? appVersion,
        string? partitionKey,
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
