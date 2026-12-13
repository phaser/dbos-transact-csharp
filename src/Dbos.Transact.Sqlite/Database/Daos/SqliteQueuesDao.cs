using System.Data;
using System.Data.Common;
using System.Text.Json;
using Dapper;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Sqlite.Database.Daos;

/// <summary>
/// SQLite-backed implementation of <see cref="QueuesDao"/>.
/// SQLite does not support row-level locking, so <c>BEGIN IMMEDIATE</c>
/// (mapped as <see cref="IsolationLevel.Serializable"/>) serialises concurrent dequeue
/// across connections — no double-claim is possible.
/// Port of Java's <c>QueuesDAO</c>.
/// </summary>
public sealed class SqliteQueuesDao : QueuesDao
{
    private readonly Func<DbConnection> _connectionFactory;

    public SqliteQueuesDao(Func<DbConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    private sealed class PendingCountRow
    {
        public string? ExecutorId { get; set; }
        public int Count { get; set; }
    }

    public override async Task<bool> ClearQueueAssignmentAsync(string workflowId, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
               SET started_at_epoch_ms = NULL,
                   status = @Enqueued
             WHERE workflow_uuid = @WorkflowId
               AND queue_name IS NOT NULL
               AND status = @Pending
            """;
        await using var connection = _connectionFactory();
        var affected = await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            Enqueued = WorkflowState.Enqueued.ToDbString(),
            Pending = WorkflowState.Pending.ToDbString(),
            WorkflowId = workflowId,
        }, cancellationToken: ct)).ConfigureAwait(false);
        return affected > 0;
    }

    public override async Task<IReadOnlyList<string>> GetQueuePartitionsAsync(
        string queueName, CancellationToken ct = default)
    {
        const string sql = """
            SELECT DISTINCT queue_partition_key
            FROM workflow_status
            WHERE queue_name = @QueueName
              AND status = @Enqueued
              AND queue_partition_key IS NOT NULL
            """;
        await using var connection = _connectionFactory();
        var partitions = await connection.QueryAsync<string>(new CommandDefinition(sql, new
        {
            QueueName = queueName,
            Enqueued = WorkflowState.Enqueued.ToDbString(),
        }, cancellationToken: ct)).ConfigureAwait(false);
        return partitions.ToList();
    }

    public override async Task<IReadOnlyList<string>> GetAndStartQueuedWorkflowsAsync(
        Queue queue, string executorId, string? appVersion, string? partitionKey,
        string ownerXid, IReadOnlyCollection<WorkflowKey>? workflows, IReadOnlyCollection<string>? serializations,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ownerXid);
        if (string.IsNullOrEmpty(partitionKey))
            partitionKey = null;
        // An executor with no registered workflow can run nothing it would claim.
        if (workflows is { Count: 0 })
            return Array.Empty<string>();

        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        // BEGIN IMMEDIATE acquires a write lock upfront, preventing concurrent claim races.
        using var tx = connection.BeginTransaction(IsolationLevel.Serializable);

        // 1. Rate-limit check
        int numRecentQueries = 0;
        if (queue.RateLimit is not null)
        {
            var cutoffMs = DateTimeOffset.UtcNow.Subtract(queue.RateLimit.Period).ToUnixTimeMilliseconds();
            var limiterSql = new System.Text.StringBuilder("""
                SELECT COUNT(*)
                FROM workflow_status
                WHERE queue_name = @QueueName
                  AND status NOT IN (@Enqueued, @Delayed)
                  AND started_at_epoch_ms > @CutoffMs
                """);
            if (partitionKey is not null)
                limiterSql.Append(" AND queue_partition_key = @PartitionKey");

            numRecentQueries = await connection.ExecuteScalarAsync<int>(
                new CommandDefinition(limiterSql.ToString(), new
                {
                    QueueName = queue.Name,
                    Enqueued = WorkflowState.Enqueued.ToDbString(),
                    Delayed = WorkflowState.Delayed.ToDbString(),
                    CutoffMs = cutoffMs,
                    PartitionKey = partitionKey,
                }, transaction: tx, cancellationToken: ct)).ConfigureAwait(false);

            if (numRecentQueries >= queue.RateLimit.Limit)
            {
                tx.Rollback();
                return Array.Empty<string>();
            }
        }

        // 2. Concurrency-limit check
        int maxTasks = 100;
        if (queue.WorkerConcurrency is not null || queue.Concurrency is not null)
        {
            var pendingSql = new System.Text.StringBuilder("""
                SELECT executor_id AS ExecutorId, COUNT(*) AS Count
                FROM workflow_status
                WHERE queue_name = @QueueName AND status = @Pending
                """);
            if (partitionKey is not null)
                pendingSql.Append(" AND queue_partition_key = @PartitionKey");
            pendingSql.Append(" GROUP BY executor_id");

            var pendingRows = await connection.QueryAsync<PendingCountRow>(
                new CommandDefinition(pendingSql.ToString(), new
                {
                    QueueName = queue.Name,
                    Pending = WorkflowState.Pending.ToDbString(),
                    PartitionKey = partitionKey,
                }, transaction: tx, cancellationToken: ct)).ConfigureAwait(false);

            var pendingByExecutor = pendingRows
                .Where(r => r.ExecutorId is not null)
                .ToDictionary(r => r.ExecutorId!, r => r.Count);
            int localPending = pendingByExecutor.GetValueOrDefault(executorId, 0);

            if (queue.WorkerConcurrency is not null)
                maxTasks = Math.Max(0, queue.WorkerConcurrency.Value - localPending);

            if (queue.Concurrency is not null)
            {
                int globalPending = pendingByExecutor.Values.Sum();
                int available = Math.Max(0, queue.Concurrency.Value - globalPending);
                if (available < maxTasks)
                    maxTasks = available;
            }
        }

        if (maxTasks <= 0)
        {
            tx.Rollback();
            return Array.Empty<string>();
        }

        // 3. SELECT workflows to dequeue (no row-level locking in SQLite; BEGIN IMMEDIATE serialises access)
        var orderClause = queue.PriorityEnabled
            ? "ORDER BY priority ASC, created_at ASC"
            : "ORDER BY created_at ASC";

        var selectSql = new System.Text.StringBuilder("""
            SELECT workflow_uuid
            FROM workflow_status
            WHERE queue_name = @QueueName
              AND status = @Enqueued
              AND (application_version = @AppVersion OR application_version IS NULL)
            """);
        var selectParameters = new DynamicParameters(new
        {
            QueueName = queue.Name,
            Enqueued = WorkflowState.Enqueued.ToDbString(),
            AppVersion = appVersion,
            PartitionKey = partitionKey,
            MaxTasks = maxTasks,
        });
        if (partitionKey is not null)
            selectSql.Append(" AND queue_partition_key = @PartitionKey");
        // Only what this executor has registered, each component compared on its own (a joined name/class/instance
        // string is ambiguous): any other row stays ENQUEUED for an executor that can run it. The keys travel as one
        // JSON array of [name, class, instance] and are matched through json_each, a flat set whatever their number:
        // one OR term per key would pass SQLite's expression depth limit (1000) and fail every poll.
        if (workflows is not null)
        {
            selectParameters.Add("Workflows", JsonSerializer.Serialize(
                workflows.Select(w => new[] { w.WorkflowName, w.ClassName, w.InstanceName })));
            selectSql.Append(' ').Append("""
                AND EXISTS (SELECT 1 FROM json_each(@Workflows) AS k
                            WHERE json_extract(k.value, '$[0]') = COALESCE(name, '')
                              AND json_extract(k.value, '$[1]') = COALESCE(class_name, '')
                              AND json_extract(k.value, '$[2]') = COALESCE(config_name, ''))
                """);
        }
        // Only what this executor can read: a row recorded in another serialization stays ENQUEUED for an executor
        // that knows it. A row recorded with none is read with the executor's own.
        if (serializations is not null)
        {
            selectParameters.Add("Serializations", serializations.ToArray());
            selectSql.Append(" AND (serialization IS NULL OR serialization IN @Serializations)");
        }
        selectSql.Append(' ').Append(orderClause).Append(" LIMIT @MaxTasks");

        var dequeuedIds = (await connection.QueryAsync<string>(
            new CommandDefinition(selectSql.ToString(), selectParameters, transaction: tx, cancellationToken: ct))
            .ConfigureAwait(false)).ToList();

        // 4. UPDATE selected workflows to PENDING. The claim installs the owner token and counts the attempt in the
        // same statement, so the start that follows runs only under this token (as Java's startQueuedWorkflows). The
        // count saturates (see RecoveryAttemptCount): it is then past every cutoff a workflow may set.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var updateSql = $"""
            UPDATE workflow_status
               SET status = @Pending,
                   application_version = @AppVersion,
                   executor_id = @ExecutorId,
                   owner_xid = @OwnerXid,
                   recovery_attempts = {RecoveryAttemptCount.IncrementedSql("recovery_attempts", "1")},
                   started_at_epoch_ms = @Now,
                   workflow_deadline_epoch_ms = CASE
                       WHEN workflow_timeout_ms IS NULL OR workflow_deadline_epoch_ms IS NOT NULL
                       THEN workflow_deadline_epoch_ms
                       WHEN workflow_timeout_ms > @LatestDeadline - @Now
                       THEN @LatestDeadline
                       ELSE @Now + workflow_timeout_ms
                   END
             WHERE workflow_uuid = @WorkflowId AND status = @Enqueued
            """;

        var updated = new List<string>();
        foreach (var id in dequeuedIds)
        {
            if (queue.RateLimit is not null && updated.Count + numRecentQueries >= queue.RateLimit.Limit)
                break;

            var claimed = await connection.ExecuteAsync(new CommandDefinition(updateSql, new
            {
                Pending = WorkflowState.Pending.ToDbString(),
                Enqueued = WorkflowState.Enqueued.ToDbString(),
                AppVersion = appVersion,
                ExecutorId = executorId,
                OwnerXid = ownerXid,
                Now = now,
                // The last deadline the executor can read back (a DateTimeOffset), also for a timeout near its maximum.
                LatestDeadline = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds(),
                WorkflowId = id,
            }, transaction: tx, cancellationToken: ct)).ConfigureAwait(false);
            if (claimed == 1)
                updated.Add(id);
        }

        if (updated.Count > 0)
            tx.Commit();
        else
            tx.Rollback();

        return updated;
    }

    public override async Task<IReadOnlyList<string>> ReenqueueForRecoveryAsync(
        IReadOnlyList<string> executorIds, string? appVersion, string recoveryQueueName, CancellationToken ct = default)
    {
        if (executorIds.Count == 0)
            return [];

        var parameters = new DynamicParameters();
        var placeholders = executorIds.Select((id, i) => { parameters.Add($"e{i}", id); return $"@e{i}"; });
        parameters.Add("Enqueued", WorkflowState.Enqueued.ToDbString());
        parameters.Add("Pending", WorkflowState.Pending.ToDbString());
        parameters.Add("RecoveryQueue", recoveryQueueName);
        parameters.Add("AppVersion", appVersion);
        // One statement: a row is either returned to its queue here or left alone, and the queue's ENQUEUED -> PENDING
        // claim then admits exactly one runner. Clearing owner_xid stops an execution still running at its next
        // checkpoint.
        var sql = $"""
            UPDATE workflow_status
               SET status = @Enqueued,
                   started_at_epoch_ms = NULL,
                   owner_xid = NULL,
                   updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000),
                   queue_name = COALESCE(NULLIF(queue_name, ''), @RecoveryQueue)
             WHERE status = @Pending
               AND executor_id IN ({string.Join(',', placeholders)})
               AND (@AppVersion IS NULL OR application_version = @AppVersion)
            RETURNING workflow_uuid
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var ids = await connection.QueryAsync<string>(new CommandDefinition(sql, parameters, cancellationToken: ct)).ConfigureAwait(false);
        return ids.ToList();
    }
}
