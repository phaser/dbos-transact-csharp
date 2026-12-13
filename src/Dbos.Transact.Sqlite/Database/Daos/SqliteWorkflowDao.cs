using System.Data;
using System.Data.Common;
using Dapper;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Sqlite.Database.Daos;

/// <summary>
/// SQLite-backed implementation of <see cref="WorkflowDao"/>.
/// SQLite has no schema prefixes; all tables are in the default database.
/// </summary>
public sealed class SqliteWorkflowDao : WorkflowDao
{
    private readonly Func<DbConnection> _connectionFactory;

    public SqliteWorkflowDao(Func<DbConnection> connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    // ── Internal DTO used for Dapper result mapping ───────────────────────────

    private sealed class WorkflowStatusRow
    {
        public string? WorkflowId { get; set; }
        public string? Status { get; set; }
        public string? WorkflowName { get; set; }
        public string? ClassName { get; set; }
        public string? InstanceName { get; set; }
        public string? AuthenticatedUser { get; set; }
        public string? AssumedRole { get; set; }
        public string? AuthenticatedRoles { get; set; }
        public string? Inputs { get; set; }
        public string? Output { get; set; }
        public string? Error { get; set; }
        public string? ExecutorId { get; set; }
        public long? CreatedAt { get; set; }
        public long? UpdatedAt { get; set; }
        public string? AppVersion { get; set; }
        public string? AppId { get; set; }
        public long? RecoveryAttempts { get; set; } // read wide: see RecoveryAttemptCount
        public string? QueueName { get; set; }
        public long? TimeoutMs { get; set; }
        public long? DeadlineEpochMs { get; set; }
        public long? StartedAt { get; set; }
        public string? DeduplicationId { get; set; }
        public int? Priority { get; set; }
        public string? QueuePartitionKey { get; set; }
        public string? ForkedFrom { get; set; }
        public string? ParentWorkflowId { get; set; }
        public long? WasForkedFromRaw { get; set; }
        public long? DelayUntilEpochMs { get; set; }
        public string? Serialization { get; set; }

        public WorkflowStatus ToWorkflowStatus() => new(
            WorkflowId: WorkflowId,
            Status: Status is not null ? WorkflowStateExtensions.ParseDbStatus(Status) : null,
            WorkflowName: WorkflowName,
            ClassName: ClassName,
            InstanceName: InstanceName,
            AuthenticatedUser: AuthenticatedUser,
            AssumedRole: AssumedRole,
            AuthenticatedRoles: AuthenticatedRoles?.Split(',', StringSplitOptions.RemoveEmptyEntries),
            Input: null,
            Output: Output,
            Error: Error is not null ? new ErrorResult(null, null, Error, Serialization, null) : null,
            ExecutorId: ExecutorId,
            CreatedAt: CreatedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(CreatedAt.Value) : null,
            UpdatedAt: UpdatedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(UpdatedAt.Value) : null,
            AppVersion: AppVersion,
            AppId: AppId,
            RecoveryAttempts: RecoveryAttempts is { } attempts ? RecoveryAttemptCount.FromStored(attempts) : null,
            QueueName: QueueName,
            Timeout: TimeoutMs.HasValue ? TimeSpan.FromMilliseconds(TimeoutMs.Value) : null,
            Deadline: DeadlineEpochMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(DeadlineEpochMs.Value) : null,
            StartedAt: StartedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(StartedAt.Value) : null,
            DeduplicationId: DeduplicationId,
            Priority: Priority,
            QueuePartitionKey: QueuePartitionKey,
            ForkedFrom: ForkedFrom,
            ParentWorkflowId: ParentWorkflowId,
            WasForkedFrom: WasForkedFromRaw.HasValue ? WasForkedFromRaw.Value != 0 : null,
            DelayUntil: DelayUntilEpochMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(DelayUntilEpochMs.Value) : null,
            Serialization: Serialization);
    }

    // SQLite does not support schemas — column aliases match the Postgres DAO for consistency
    // Every column but the payloads (inputs, output, error): a list selects those only as asked (#96).
    private const string WorkflowStatusSummaryColumns = """
        workflow_uuid AS WorkflowId,
        status AS Status,
        name AS WorkflowName,
        class_name AS ClassName,
        config_name AS InstanceName,
        authenticated_user AS AuthenticatedUser,
        assumed_role AS AssumedRole,
        authenticated_roles AS AuthenticatedRoles,
        executor_id AS ExecutorId,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        application_version AS AppVersion,
        application_id AS AppId,
        recovery_attempts AS RecoveryAttempts,
        queue_name AS QueueName,
        workflow_timeout_ms AS TimeoutMs,
        workflow_deadline_epoch_ms AS DeadlineEpochMs,
        started_at_epoch_ms AS StartedAt,
        deduplication_id AS DeduplicationId,
        priority AS Priority,
        queue_partition_key AS QueuePartitionKey,
        forked_from AS ForkedFrom,
        parent_workflow_id AS ParentWorkflowId,
        was_forked_from AS WasForkedFromRaw,
        delay_until_epoch_ms AS DelayUntilEpochMs,
        serialization AS Serialization
        """;

    private const string WorkflowStatusColumns =
        WorkflowStatusSummaryColumns + ", inputs AS Inputs, output AS Output, error AS Error";

    // A list never selects inputs, since it does not fill Input from them (#105); it selects output and error
    // unless LoadOutput is false.
    private static string ListColumns(ListWorkflowsInput input) => input.LoadOutput == false
        ? WorkflowStatusSummaryColumns
        : WorkflowStatusSummaryColumns + ", output AS Output, error AS Error";

    // ── Core operations ───────────────────────────────────────────────────────

    public override async Task<WorkflowStatus?> GetWorkflowStatusAsync(string workflowId, CancellationToken ct = default)
    {
        const string sql = $"""
            SELECT {WorkflowStatusColumns}
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<WorkflowStatusRow>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
        return row?.ToWorkflowStatus();
    }

    public override async Task<string?> GetWorkflowSerializationAsync(string workflowId, CancellationToken ct = default)
    {
        const string sql = "SELECT serialization FROM workflow_status WHERE workflow_uuid = @WorkflowId";
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
    }

    public override async Task<string?> GetWorkflowInputsAsync(string workflowId, CancellationToken ct = default)
    {
        const string sql = "SELECT inputs FROM workflow_status WHERE workflow_uuid = @WorkflowId";
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
    }

    public override async Task RecordWorkflowOutputAsync(string workflowId, string? result, string? ownerXid, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
            SET output = @Output, status = 'SUCCESS',
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid = @WorkflowId AND (@OwnerXid IS NULL OR (owner_xid = @OwnerXid AND status = 'PENDING'))
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var updated = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { WorkflowId = workflowId, Output = result, OwnerXid = ownerXid }, cancellationToken: ct));
        if (updated == 0 && ownerXid is not null)
            throw new DbosWorkflowOwnershipLostException(workflowId);
    }

    public override async Task RecordWorkflowErrorAsync(string workflowId, string? errorPayload, string? ownerXid, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
            SET error = @Error, status = 'ERROR',
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid = @WorkflowId AND (@OwnerXid IS NULL OR (owner_xid = @OwnerXid AND status = 'PENDING'))
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var updated = await connection.ExecuteAsync(
            new CommandDefinition(sql, new { WorkflowId = workflowId, Error = errorPayload, OwnerXid = ownerXid }, cancellationToken: ct));
        if (updated == 0 && ownerXid is not null)
            throw new DbosWorkflowOwnershipLostException(workflowId);
    }

    private sealed class ClaimRow
    {
        public string? Status { get; set; }
        public string? OwnerXid { get; set; }
        public long RecoveryAttempts { get; set; } // read wide: see RecoveryAttemptCount
        public long? DeadlineEpochMs { get; set; }
        public string? Serialization { get; set; }
    }

    public override async Task<WorkflowClaim?> GetWorkflowClaimAsync(string workflowId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT status AS Status, owner_xid AS OwnerXid, recovery_attempts AS RecoveryAttempts,
                   workflow_deadline_epoch_ms AS DeadlineEpochMs, serialization AS Serialization
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<ClaimRow>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
        return row is null
            ? null
            : new WorkflowClaim(WorkflowStateExtensions.ParseDbStatus(row.Status!), row.OwnerXid,
                RecoveryAttemptCount.FromStored(row.RecoveryAttempts), row.DeadlineEpochMs, row.Serialization);
    }

    public override async Task<bool> DeadLetterOwnedWorkflowAsync(string workflowId, string ownerXid, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
            SET status = @MaxStatus, deduplication_id = NULL, started_at_epoch_ms = NULL, owner_xid = NULL,
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { MaxStatus = WorkflowState.MaxRecoveryAttemptsExceeded.ToDbString(), WorkflowId = workflowId, OwnerXid = ownerXid },
            cancellationToken: ct)) > 0;
    }

    public override async Task<bool> CancelOwnedWorkflowAsync(string workflowId, string ownerXid, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
            SET status = 'CANCELLED', owner_xid = NULL,
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(sql,
            new { WorkflowId = workflowId, OwnerXid = ownerXid }, cancellationToken: ct)) > 0;
    }

    // The stored text of the active states, which a QueuesOnly list keeps when it has no state filter.
    private static readonly string[] ActiveStatuses =
        Enum.GetValues<WorkflowState>().Where(s => s.IsActive()).Select(s => s.ToDbString()).ToArray();

    public override async Task<IReadOnlyList<WorkflowStatus>> ListWorkflowsAsync(ListWorkflowsInput input, CancellationToken ct = default)
    {
        var sql = new System.Text.StringBuilder($"SELECT {ListColumns(input)} FROM workflow_status WHERE 1=1");
        var parameters = new DynamicParameters();

        // SQLite does not support ANY(@array) — use IN with individual params
        if (input.WorkflowIds?.Count > 0)
        {
            var ids = input.WorkflowIds.Select((id, i) => { parameters.Add($"wid{i}", id); return $"@wid{i}"; });
            sql.Append(" AND workflow_uuid IN (" + string.Join(',', ids) + ")");
        }
        if (input.WorkflowName?.Count > 0)
        {
            var names = input.WorkflowName.Select((n, i) => { parameters.Add($"wn{i}", n); return $"@wn{i}"; });
            sql.Append(" AND name IN (" + string.Join(',', names) + ")");
        }
        if (input.Status?.Count > 0)
        {
            var statuses = input.Status.Select((s, i) => { parameters.Add($"st{i}", s.ToDbString()); return $"@st{i}"; });
            sql.Append(" AND status IN (" + string.Join(',', statuses) + ")");
        }
        if (input.StartTime.HasValue)
        {
            sql.Append(" AND created_at >= @StartTime");
            parameters.Add("StartTime", input.StartTime.Value.ToUnixTimeMilliseconds());
        }
        if (input.EndTime.HasValue)
        {
            sql.Append(" AND created_at <= @EndTime");
            parameters.Add("EndTime", input.EndTime.Value.ToUnixTimeMilliseconds());
        }
        if (input.ApplicationVersion?.Count > 0)
        {
            var versions = input.ApplicationVersion.Select((v, i) => { parameters.Add($"av{i}", v); return $"@av{i}"; });
            sql.Append(" AND application_version IN (" + string.Join(',', versions) + ")");
        }
        if (input.ExecutorIds?.Count > 0)
        {
            var executors = input.ExecutorIds.Select((e, i) => { parameters.Add($"ex{i}", e); return $"@ex{i}"; });
            sql.Append(" AND executor_id IN (" + string.Join(',', executors) + ")");
        }
        if (input.WorkflowIdPrefix?.Count > 0)
        {
            // A prefix is compared exactly: byte for byte (COLLATE BINARY), with no LIKE wildcards and no case folding,
            // as on PostgreSQL. The prefixes travel as one JSON array through json_each, as in SqliteSchedulesDao, so
            // their number never reaches SQLite's expression depth limit.
            sql.Append(" AND EXISTS (SELECT 1 FROM json_each(@WorkflowIdPrefixes) AS p"
                + " WHERE substr(workflow_uuid, 1, length(p.value)) = p.value COLLATE BINARY)");
            parameters.Add("WorkflowIdPrefixes", System.Text.Json.JsonSerializer.Serialize(input.WorkflowIdPrefix));
        }
        if (input.AuthenticatedUser?.Count > 0)
        {
            var users = input.AuthenticatedUser.Select((u, i) => { parameters.Add($"au{i}", u); return $"@au{i}"; });
            sql.Append(" AND authenticated_user IN (" + string.Join(',', users) + ")");
        }
        if (input.ClassName is not null)
        {
            sql.Append(" AND class_name = @ClassName");
            parameters.Add("ClassName", input.ClassName);
        }
        if (input.InstanceName is not null)
        {
            sql.Append(" AND config_name = @InstanceName");
            parameters.Add("InstanceName", input.InstanceName);
        }
        if (input.QueueName?.Count > 0)
        {
            var queues = input.QueueName.Select((q, i) => { parameters.Add($"qn{i}", q); return $"@qn{i}"; });
            sql.Append(" AND queue_name IN (" + string.Join(',', queues) + ")");
        }
        if (input.ForkedFrom?.Count > 0)
        {
            var sources = input.ForkedFrom.Select((f, i) => { parameters.Add($"ff{i}", f); return $"@ff{i}"; });
            sql.Append(" AND forked_from IN (" + string.Join(',', sources) + ")");
        }
        if (input.ParentWorkflowId?.Count > 0)
        {
            var parents = input.ParentWorkflowId.Select((p, i) => { parameters.Add($"pw{i}", p); return $"@pw{i}"; });
            sql.Append(" AND parent_workflow_id IN (" + string.Join(',', parents) + ")");
        }
        if (input.WasForkedFrom.HasValue)
        {
            sql.Append(" AND was_forked_from = @WasForkedFrom");
            parameters.Add("WasForkedFrom", input.WasForkedFrom.Value ? 1 : 0);
        }
        if (input.HasParent.HasValue)
            sql.Append(input.HasParent.Value ? " AND parent_workflow_id IS NOT NULL" : " AND parent_workflow_id IS NULL");
        if (input.QueuesOnly == true)
        {
            sql.Append(" AND queue_name IS NOT NULL");
            if (!(input.Status?.Count > 0))
            {
                var active = ActiveStatuses.Select((a, i) => { parameters.Add($"as{i}", a); return $"@as{i}"; });
                sql.Append(" AND status IN (" + string.Join(',', active) + ")");
            }
        }

        // The workflow ID breaks ties of created_at, in the same direction, so that pages of the same list never repeat or
        // skip a row; rows with different created_at keep their order.
        sql.Append(input.SortDesc == false
            ? " ORDER BY created_at ASC, workflow_uuid ASC"
            : " ORDER BY created_at DESC, workflow_uuid DESC");

        if (input.Limit.HasValue)
        {
            sql.Append(" LIMIT @Limit");
            parameters.Add("Limit", input.Limit.Value);
        }
        if (input.Offset.HasValue)
        {
            sql.Append(" OFFSET @Offset");
            parameters.Add("Offset", input.Offset.Value);
        }

        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var rows = await connection.QueryAsync<WorkflowStatusRow>(
            new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct));
        return rows.Select(r => r.ToWorkflowStatus()).ToList();
    }

    public override async Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(
        IReadOnlyList<string> executorIds, string? appVersion, CancellationToken ct = default)
    {
        var parameters = new DynamicParameters();
        var placeholders = executorIds.Select((id, i) => { parameters.Add($"e{i}", id); return $"@e{i}"; });
        parameters.Add("AppVersion", appVersion);
        var sql = $"""
            SELECT {WorkflowStatusColumns}
            FROM workflow_status
            WHERE status = 'PENDING'
              AND executor_id IN ({string.Join(',', placeholders)})
              AND (@AppVersion IS NULL OR application_version = @AppVersion)
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var rows = await connection.QueryAsync<WorkflowStatusRow>(
            new CommandDefinition(sql, parameters, cancellationToken: ct));
        return rows.Select(r => r.ToWorkflowStatus()).ToList();
    }

    public override async Task CancelWorkflowsAsync(IReadOnlyList<string> workflowIds, CancellationToken ct = default)
    {
        var parameters = new DynamicParameters();
        var placeholders = workflowIds.Select((id, i) => { parameters.Add($"w{i}", id); return $"@w{i}"; });
        var sql = $"""
            UPDATE workflow_status
            SET status = 'CANCELLED',
                owner_xid = NULL,
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid IN ({string.Join(',', placeholders)})
              AND status IN ('PENDING', 'ENQUEUED', 'DELAYED')
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    public override async Task ResumeWorkflowsAsync(IReadOnlyList<string> workflowIds, string? queueName, CancellationToken ct = default)
    {
        var parameters = new DynamicParameters();
        var placeholders = workflowIds.Select((id, i) => { parameters.Add($"w{i}", id); return $"@w{i}"; });
        parameters.Add("QueueName", queueName);
        parameters.Add("InternalQueue", Constants.DbosInternalQueue);
        var sql = $"""
            UPDATE workflow_status
            SET status = 'ENQUEUED',
                queue_name = COALESCE(@QueueName, queue_name, @InternalQueue),
                updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000)
            WHERE workflow_uuid IN ({string.Join(',', placeholders)})
              AND status = 'CANCELLED'
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, parameters, cancellationToken: ct));
    }

    // ── InitWorkflowStatus ────────────────────────────────────────────────────

    private sealed class InitResultRow
    {
        public long RecoveryAttempts { get; set; } // read wide: see RecoveryAttemptCount
        public string? Status { get; set; }
        public string? WorkflowName { get; set; }
        public string? ClassName { get; set; }
        public string? InstanceName { get; set; }
        public string? QueueName { get; set; }
        public long? DeadlineEpochMs { get; set; }
        public string? OwnerXid { get; set; }
        public string? Serialization { get; set; }
    }

    private const string InitResultColumns = """
        recovery_attempts AS RecoveryAttempts,
        status AS Status,
        name AS WorkflowName,
        class_name AS ClassName,
        config_name AS InstanceName,
        queue_name AS QueueName,
        workflow_deadline_epoch_ms AS DeadlineEpochMs,
        owner_xid AS OwnerXid,
        serialization AS Serialization
        """;

    // The insert of a new status row, shared by a start and a child start: PENDING under the owner token, or ENQUEUED
    // (DELAYED with a delay) with a queue, with no attempt counted for a queued row. INSERT OR IGNORE: a row with the ID,
    // or one that holds the deduplication ID on the queue (the unique index), leaves the insert undone and is not touched.
    internal const string StatusInsertSql = """
        INSERT OR IGNORE INTO workflow_status (
            workflow_uuid, status, inputs,
            name, class_name, config_name,
            queue_name, deduplication_id, priority, queue_partition_key, delay_until_epoch_ms,
            authenticated_user, assumed_role, authenticated_roles,
            executor_id, application_version, application_id,
            created_at, updated_at, recovery_attempts,
            workflow_timeout_ms, workflow_deadline_epoch_ms,
            parent_workflow_id, owner_xid, serialization
        ) VALUES (
            @WorkflowId, @Status, @Inputs,
            @WorkflowName, @ClassName, @InstanceName,
            @QueueName, @DeduplicationId, @Priority, @QueuePartitionKey, @DelayUntilEpochMs,
            @AuthenticatedUser, @AssumedRole, @AuthenticatedRoles,
            @ExecutorId, @AppVersion, @AppId,
            @Now, @Now, @RecoveryAttempts,
            @TimeoutMs, @DeadlineEpochMs,
            @ParentWorkflowId, @OwnerXid, @Serialization
        )
        """;

    internal static object StatusInsertParameters(WorkflowStatusInternal initStatus, string ownerXid, long now)
    {
        var state = initStatus.QueueName is null
            ? WorkflowState.Pending
            : initStatus.Delay is null ? WorkflowState.Enqueued : WorkflowState.Delayed;
        return new
        {
            WorkflowId = initStatus.WorkflowId,
            Status = state.ToDbString(),
            Inputs = initStatus.Inputs,
            WorkflowName = initStatus.WorkflowName,
            ClassName = initStatus.ClassName,
            InstanceName = initStatus.InstanceName,
            QueueName = initStatus.QueueName,
            DeduplicationId = initStatus.DeduplicationId,
            Priority = initStatus.Priority ?? 0,
            QueuePartitionKey = initStatus.QueuePartitionKey,
            DelayUntilEpochMs = initStatus.DelayMs.HasValue ? now + initStatus.DelayMs.Value : (long?)null,
            AuthenticatedUser = initStatus.AuthenticatedUser,
            AssumedRole = initStatus.AssumedRole,
            AuthenticatedRoles = initStatus.AuthenticatedRoles is not null
                ? System.Text.Json.JsonSerializer.Serialize(initStatus.AuthenticatedRoles)
                : null,
            ExecutorId = initStatus.ExecutorId,
            AppVersion = initStatus.AppVersion,
            AppId = initStatus.AppId,
            Now = now,
            RecoveryAttempts = state is WorkflowState.Enqueued or WorkflowState.Delayed ? 0 : 1,
            TimeoutMs = initStatus.TimeoutMs,
            DeadlineEpochMs = initStatus.DeadlineEpochMs,
            ParentWorkflowId = initStatus.ParentWorkflowId,
            OwnerXid = ownerXid,
            Serialization = initStatus.Serialization,
        };
    }

    public override async Task<WorkflowInitResult> InitWorkflowStatusAsync(
        WorkflowStatusInternal initStatus, int maxRetries, bool isRecoveryRequest, bool isDequeuedRequest, CancellationToken ct = default)
    {
        var ownerXid = Guid.NewGuid().ToString();
        var incrementAttempts = isRecoveryRequest || isDequeuedRequest;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        // BEGIN IMMEDIATE acquires a write lock upfront, preventing concurrent insert races.
        using var tx = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);

        WorkflowInitResult? result = null;
        Exception? toThrow = null;
        bool finalised = false;

        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                StatusInsertSql, StatusInsertParameters(initStatus, ownerXid, now), transaction: tx, cancellationToken: ct));

            var selectSql = $"SELECT {InitResultColumns} FROM workflow_status WHERE workflow_uuid = @WorkflowId";
            var row = await connection.QuerySingleOrDefaultAsync<InitResultRow>(
                new CommandDefinition(selectSql, new { WorkflowId = initStatus.WorkflowId }, transaction: tx, cancellationToken: ct));

            // INSERT OR IGNORE silently swallows all constraint violations including the dedup unique index.
            // If the row is missing after INSERT, it was a dedup violation on (queue_name, deduplication_id).
            if (row is null)
            {
                tx.Rollback();
                finalised = true;
                throw new DbosQueueDuplicatedException(
                    initStatus.WorkflowId,
                    initStatus.QueueName ?? string.Empty,
                    initStatus.DeduplicationId ?? string.Empty);
            }

            // If this is an existing row owned by someone else and we're here for recovery/dequeue, increment the attempt
            // counter (saturated, see RecoveryAttemptCount) and, on a PENDING workflow that holds no owner token (a
            // resumed or a legacy row), install this execution's. The update is kept only when that token went in: on
            // any other row (one that holds a token, a finished, cancelled or dead-lettered one) the check below rolls
            // it back, attempts and executor too. A recovery returns a held row to its queue first (clearing the
            // token), and the queue's claim then takes it.
            if (row.OwnerXid != ownerXid && incrementAttempts)
            {
                var updateSql = $"""
                    UPDATE workflow_status
                    SET recovery_attempts = CASE
                            WHEN status NOT IN ('ENQUEUED', 'DELAYED') THEN {RecoveryAttemptCount.IncrementedSql("recovery_attempts", "1")}
                            ELSE recovery_attempts
                        END,
                        updated_at = @Now,
                        executor_id = CASE
                            WHEN status NOT IN ('ENQUEUED', 'DELAYED') THEN @ExecutorId
                            ELSE executor_id
                        END,
                        owner_xid = CASE
                            WHEN status = 'PENDING' AND owner_xid IS NULL THEN @OwnerXid
                            ELSE owner_xid
                        END
                    WHERE workflow_uuid = @WorkflowId
                    """;
                await connection.ExecuteAsync(new CommandDefinition(updateSql,
                    new { Now = now, ExecutorId = initStatus.ExecutorId, WorkflowId = initStatus.WorkflowId, OwnerXid = ownerXid },
                    transaction: tx, cancellationToken: ct));

                row = await connection.QuerySingleOrDefaultAsync<InitResultRow>(
                    new CommandDefinition(selectSql, new { WorkflowId = initStatus.WorkflowId }, transaction: tx, cancellationToken: ct))
                    ?? throw new InvalidOperationException($"Workflow row disappeared during update: {initStatus.WorkflowId}");
            }

            if (row.WorkflowName != initStatus.WorkflowName)
                throw new DbosConflictingWorkflowException(initStatus.WorkflowId,
                    $"Workflow already exists with function name '{row.WorkflowName}' but '{initStatus.WorkflowName}' was requested.");
            if (row.ClassName != initStatus.ClassName)
                throw new DbosConflictingWorkflowException(initStatus.WorkflowId,
                    $"Workflow already exists with class name '{row.ClassName}' but '{initStatus.ClassName}' was requested.");
            if ((row.InstanceName ?? string.Empty) != (initStatus.InstanceName ?? string.Empty))
                throw new DbosConflictingWorkflowException(initStatus.WorkflowId,
                    $"Workflow already exists with config name '{row.InstanceName}' but '{initStatus.InstanceName}' was requested.");

            var workflowState = WorkflowStateExtensions.ParseDbStatus(row.Status!);

            // Another execution's row, whose token this call did not install: left exactly as it was. A plain start
            // never runs it, and a recovery or dequeue start runs only a row it took above.
            if (row.OwnerXid != ownerXid)
            {
                tx.Rollback();
                finalised = true;
                if (workflowState == WorkflowState.MaxRecoveryAttemptsExceeded)
                    // Dead-lettered earlier, by an execution whose limit the row does not store: unknown here.
                    toThrow = new DbosMaxRecoveryAttemptsExceededException(initStatus.WorkflowId);
                else
                    result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, false, row.Serialization);
            }
            else if (row.RecoveryAttempts > (long)maxRetries + 1) // in long: int.MaxValue + 1 would wrap
            {
                // Dead-lettered with its queue kept (as Java's WorkflowDAO.deadLetterWorkflows), so a resume puts it
                // back on that queue; it has no owner any more. Under this call's token: the exception says the row
                // was dead-lettered only when this write took.
                const string markSql = """
                    UPDATE workflow_status
                    SET status = @MaxStatus, deduplication_id = NULL, started_at_epoch_ms = NULL, owner_xid = NULL
                    WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid
                    """;
                var marked = await connection.ExecuteAsync(new CommandDefinition(markSql,
                    new { MaxStatus = WorkflowState.MaxRecoveryAttemptsExceeded.ToDbString(), WorkflowId = initStatus.WorkflowId, OwnerXid = ownerXid },
                    transaction: tx, cancellationToken: ct));
                finalised = true;
                if (marked == 1)
                {
                    tx.Commit();
                    toThrow = new DbosMaxRecoveryAttemptsExceededException(initStatus.WorkflowId, maxRetries);
                }
                else
                {
                    tx.Rollback();
                    result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, false, row.Serialization);
                }
            }
            else
            {
                tx.Commit();
                finalised = true;
                result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, true, row.Serialization)
                {
                    OwnerXid = row.OwnerXid,
                };
            }
        }
        catch
        {
            if (!finalised) { try { tx.Rollback(); } catch { /* ignore */ } }
            throw;
        }

        if (toThrow is not null) throw toThrow;
        return result!;
    }

    // ── Stubbed ───────────────────────────────────────────────────────────────

    public override Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput input, CancellationToken ct = default) =>
        throw new NotImplementedException();

    // An immediate transaction, as a start: it takes the database's write lock at its BEGIN, so no other writer (a cancel,
    // a recovery, a claim of the parent) runs between the fence and the commit.
    protected override async Task<ChildStartSession> BeginChildStartAsync(CancellationToken ct)
    {
        var connection = _connectionFactory();
        try
        {
            await connection.OpenAsync(ct);
            var tx = connection.BeginTransaction(System.Data.IsolationLevel.Serializable);
            return new SqliteChildStartSession(connection, tx);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override Task RecordChildWorkflowAsync(IDbConnection connection, string workflowId, int functionId, string childWorkflowId, string? serialization, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public override Task<string?> CheckChildWorkflowAsync(string workflowId, int functionId, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public override Task DeleteWorkflowsAsync(IReadOnlyList<string> workflowIds, bool deleteChildren, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public override Task<string> ForkWorkflowAsync(string originalWorkflowId, int startStep, ForkOptions options, CancellationToken ct = default) =>
        throw new NotImplementedException();

    public override async Task TransitionDelayedWorkflowsAsync(CancellationToken ct = default)
    {
        const string sql = """
            UPDATE workflow_status
               SET status = @Enqueued
             WHERE status = @Delayed
               AND delay_until_epoch_ms <= @NowMs
            """;

        await using var connection = _connectionFactory();
        await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            Enqueued = WorkflowState.Enqueued.ToDbString(),
            Delayed = WorkflowState.Delayed.ToDbString(),
            NowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }, cancellationToken: ct)).ConfigureAwait(false);
    }

    public override async Task<WaitRecordRead> ReadWaitRecordAsync(string parentWorkflowId, int functionId, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT p.status            AS ParentStatus,
                   p.owner_xid         AS ParentOwnerXid,
                   o.function_id       AS FunctionId,
                   o.function_name     AS FunctionName,
                   o.output            AS Output,
                   o.error             AS Error,
                   o.child_workflow_id AS ChildWorkflowId,
                   o.serialization     AS Serialization
            FROM workflow_status p
            LEFT JOIN operation_outputs o ON o.workflow_uuid = p.workflow_uuid AND o.function_id = @FunctionId
            WHERE p.workflow_uuid = @ParentId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<WaitRecordRow>(new CommandDefinition(sql,
            new { ParentId = parentWorkflowId, FunctionId = functionId }, cancellationToken: ct));
        return row is null
            ? new WaitRecordRead(null, null, false)
            : new WaitRecordRead(row.ParentStatus, row.ParentOwnerXid, row.FunctionId is not null,
                row.FunctionName, row.Output, row.Error, row.ChildWorkflowId, row.Serialization);
    }

    public override async Task<WaitPollRead> ReadWaitPollAsync(string parentWorkflowId, string awaitedWorkflowId, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT p.status        AS ParentStatus,
                   p.owner_xid     AS ParentOwnerXid,
                   c.status        AS ChildStatus,
                   c.output        AS ChildOutput,
                   c.error         AS ChildError,
                   c.serialization AS ChildSerialization,
                   c.owner_xid     AS ChildOwnerXid
            FROM workflow_status p
            LEFT JOIN workflow_status c ON c.workflow_uuid = @ChildId
            WHERE p.workflow_uuid = @ParentId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<WaitPollRow>(new CommandDefinition(sql,
            new { ParentId = parentWorkflowId, ChildId = awaitedWorkflowId }, cancellationToken: ct));
        return row is null
            ? new WaitPollRead(null, null)
            : new WaitPollRead(row.ParentStatus, row.ParentOwnerXid, row.ChildStatus, row.ChildOutput, row.ChildError,
                row.ChildSerialization, row.ChildOwnerXid);
    }

    public override async Task<bool> InsertWaitRecordAsync(
        StepResult record, string ownerXid, long startedAtEpochMs, long completedAtEpochMs, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrEmpty(ownerXid);
        // One statement, so the fence and the insert cannot be split by another writer (SQLite has one writer at a time).
        var sql = $"""
            INSERT INTO operation_outputs
                (workflow_uuid, function_id, function_name, output, error, child_workflow_id, started_at_epoch_ms, completed_at_epoch_ms, serialization)
            SELECT
                @WorkflowId, @FunctionId, @FunctionName, @Output, @Error, @ChildWorkflowId, @StartedAt, @CompletedAt, @Serialization
            WHERE EXISTS (
                SELECT 1 FROM workflow_status
                WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid)
            ON CONFLICT (workflow_uuid, function_id) DO NOTHING
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            WorkflowId = record.WorkflowId,
            FunctionId = record.StepId,
            FunctionName = record.FunctionName,
            Output = record.Output,
            Error = record.Error,
            ChildWorkflowId = record.ChildWorkflowId,
            StartedAt = startedAtEpochMs,
            CompletedAt = completedAtEpochMs,
            Serialization = record.Serialization,
            OwnerXid = ownerXid,
        }, cancellationToken: ct)) > 0;
    }

    private sealed class WaitRecordRow
    {
        public string? ParentStatus { get; set; }
        public string? ParentOwnerXid { get; set; }
        public int? FunctionId { get; set; }
        public string? FunctionName { get; set; }
        public string? Output { get; set; }
        public string? Error { get; set; }
        public string? ChildWorkflowId { get; set; }
        public string? Serialization { get; set; }
    }

    private sealed class WaitPollRow
    {
        public string? ParentStatus { get; set; }
        public string? ParentOwnerXid { get; set; }
        public string? ChildStatus { get; set; }
        public string? ChildOutput { get; set; }
        public string? ChildError { get; set; }
        public string? ChildSerialization { get; set; }
        public string? ChildOwnerXid { get; set; }
    }
}
