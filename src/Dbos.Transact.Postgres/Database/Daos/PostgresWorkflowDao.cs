using System.Data;
using System.Data.Common;
using Dapper;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using Npgsql;

namespace Dbos.Transact.Postgres.Database.Daos;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="WorkflowDao"/>.
/// </summary>
public sealed class PostgresWorkflowDao : WorkflowDao
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly string _schema;
    private readonly string _schemaPrefix;

    public PostgresWorkflowDao(Func<DbConnection> connectionFactory, string schema)
    {
        _connectionFactory = connectionFactory;
        _schema = schema;
        _schemaPrefix = string.IsNullOrEmpty(schema) ? string.Empty : $"\"{schema}\".";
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
        public bool? WasForkedFrom { get; set; }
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
            WasForkedFrom: WasForkedFrom,
            DelayUntil: DelayUntilEpochMs.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(DelayUntilEpochMs.Value) : null,
            Serialization: Serialization);
    }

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
        was_forked_from AS WasForkedFrom,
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
        var sql = $"""
            SELECT {WorkflowStatusColumns}
            FROM {_schemaPrefix}workflow_status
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
        var sql = $"""
            SELECT serialization FROM {_schemaPrefix}workflow_status WHERE workflow_uuid = @WorkflowId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
    }

    public override async Task<string?> GetWorkflowInputsAsync(string workflowId, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT inputs FROM {_schemaPrefix}workflow_status WHERE workflow_uuid = @WorkflowId
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(sql, new { WorkflowId = workflowId }, cancellationToken: ct));
    }

    public override async Task RecordWorkflowOutputAsync(string workflowId, string? result, string? ownerXid, CancellationToken ct = default)
    {
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET output = @Output, status = 'SUCCESS',
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
            WHERE workflow_uuid = @WorkflowId AND (@OwnerXid::text IS NULL OR (owner_xid = @OwnerXid AND status = 'PENDING'))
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
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET error = @Error, status = 'ERROR',
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
            WHERE workflow_uuid = @WorkflowId AND (@OwnerXid::text IS NULL OR (owner_xid = @OwnerXid AND status = 'PENDING'))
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
        var sql = $"""
            SELECT status AS Status, owner_xid AS OwnerXid, recovery_attempts AS RecoveryAttempts,
                   workflow_deadline_epoch_ms AS DeadlineEpochMs, serialization AS Serialization
            FROM {_schemaPrefix}workflow_status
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
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET status = @MaxStatus, deduplication_id = NULL, started_at_epoch_ms = NULL, owner_xid = NULL,
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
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
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET status = 'CANCELLED', owner_xid = NULL,
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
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
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);

        var sql = new System.Text.StringBuilder($"SELECT {ListColumns(input)} FROM {_schemaPrefix}workflow_status WHERE 1=1");
        var parameters = new DynamicParameters();

        if (input.WorkflowIds?.Count > 0)
        {
            sql.Append(" AND workflow_uuid = ANY(@WorkflowIds)");
            parameters.Add("WorkflowIds", input.WorkflowIds.ToArray());
        }
        if (input.WorkflowName?.Count > 0)
        {
            sql.Append(" AND name = ANY(@WorkflowName)");
            parameters.Add("WorkflowName", input.WorkflowName.ToArray());
        }
        if (input.Status?.Count > 0)
        {
            sql.Append(" AND status = ANY(@Status)");
            parameters.Add("Status", input.Status.Select(s => s.ToDbString()).ToArray());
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
        if (input.QueueName?.Count > 0)
        {
            sql.Append(" AND queue_name = ANY(@QueueName)");
            parameters.Add("QueueName", input.QueueName.ToArray());
        }
        if (input.ApplicationVersion?.Count > 0)
        {
            sql.Append(" AND application_version = ANY(@ApplicationVersion)");
            parameters.Add("ApplicationVersion", input.ApplicationVersion.ToArray());
        }
        if (input.ExecutorIds?.Count > 0)
        {
            sql.Append(" AND executor_id = ANY(@ExecutorIds)");
            parameters.Add("ExecutorIds", input.ExecutorIds.ToArray());
        }
        if (input.WorkflowIdPrefix?.Count > 0)
        {
            // A prefix is a literal: %, _ and the escape (PostgreSQL's default, the backslash) match themselves.
            sql.Append(" AND workflow_uuid LIKE ANY(@WorkflowIdPrefixes)");
            parameters.Add("WorkflowIdPrefixes", input.WorkflowIdPrefix.Select(
                prefix => prefix.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%").ToArray());
        }
        if (input.AuthenticatedUser?.Count > 0)
        {
            sql.Append(" AND authenticated_user = ANY(@AuthenticatedUser)");
            parameters.Add("AuthenticatedUser", input.AuthenticatedUser.ToArray());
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
        if (input.ForkedFrom?.Count > 0)
        {
            sql.Append(" AND forked_from = ANY(@ForkedFrom)");
            parameters.Add("ForkedFrom", input.ForkedFrom.ToArray());
        }
        if (input.ParentWorkflowId?.Count > 0)
        {
            sql.Append(" AND parent_workflow_id = ANY(@ParentWorkflowId)");
            parameters.Add("ParentWorkflowId", input.ParentWorkflowId.ToArray());
        }
        if (input.WasForkedFrom.HasValue)
        {
            sql.Append(" AND was_forked_from = @WasForkedFrom");
            parameters.Add("WasForkedFrom", input.WasForkedFrom.Value);
        }
        if (input.HasParent.HasValue)
            sql.Append(input.HasParent.Value ? " AND parent_workflow_id IS NOT NULL" : " AND parent_workflow_id IS NULL");
        if (input.QueuesOnly == true)
        {
            sql.Append(" AND queue_name IS NOT NULL");
            if (!(input.Status?.Count > 0))
            {
                sql.Append(" AND status = ANY(@ActiveStatuses)");
                parameters.Add("ActiveStatuses", ActiveStatuses);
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

        var rows = await connection.QueryAsync<WorkflowStatusRow>(
            new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct));
        return rows.Select(r => r.ToWorkflowStatus()).ToList();
    }

    public override async Task<IReadOnlyList<WorkflowStatus>> GetPendingWorkflowsAsync(
        IReadOnlyList<string> executorIds, string? appVersion, CancellationToken ct = default)
    {
        var sql = $"""
            SELECT {WorkflowStatusColumns}
            FROM {_schemaPrefix}workflow_status
            WHERE status = 'PENDING'
              AND executor_id = ANY(@ExecutorIds)
              AND (@AppVersion::text IS NULL OR application_version = @AppVersion)
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var rows = await connection.QueryAsync<WorkflowStatusRow>(
            new CommandDefinition(sql, new { ExecutorIds = executorIds.ToArray(), AppVersion = appVersion }, cancellationToken: ct));
        return rows.Select(r => r.ToWorkflowStatus()).ToList();
    }

    public override async Task CancelWorkflowsAsync(IReadOnlyList<string> workflowIds, CancellationToken ct = default)
    {
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET status = 'CANCELLED',
                owner_xid = NULL,
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
            WHERE workflow_uuid = ANY(@WorkflowIds)
              AND status IN ('PENDING', 'ENQUEUED', 'DELAYED')
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, new { WorkflowIds = workflowIds.ToArray() }, cancellationToken: ct));
    }

    public override async Task ResumeWorkflowsAsync(IReadOnlyList<string> workflowIds, string? queueName, CancellationToken ct = default)
    {
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
            SET status = 'ENQUEUED',
                queue_name = COALESCE(@QueueName, queue_name, @InternalQueue),
                updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint
            WHERE workflow_uuid = ANY(@WorkflowIds)
              AND status = 'CANCELLED'
            """;
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(
            new CommandDefinition(sql, new
            {
                WorkflowIds = workflowIds.ToArray(),
                QueueName = queueName,
                InternalQueue = Constants.DbosInternalQueue,
            }, cancellationToken: ct));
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

    // The insert of a new status row, shared by a start and a child start: PENDING under the owner token, or ENQUEUED
    // (DELAYED with a delay) with a queue, with no attempt counted for a queued row.
    internal static readonly string StatusInsertColumnsAndValues = """
        (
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

    internal static DynamicParameters StatusInsertParameters(WorkflowStatusInternal initStatus, string ownerXid, long now)
    {
        var state = initStatus.QueueName is null
            ? WorkflowState.Pending
            : initStatus.Delay is null ? WorkflowState.Enqueued : WorkflowState.Delayed;
        return new DynamicParameters(new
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
        });
    }

    public override async Task<WorkflowInitResult> InitWorkflowStatusAsync(
        WorkflowStatusInternal initStatus, int maxRetries, bool isRecoveryRequest, bool isDequeuedRequest, CancellationToken ct = default)
    {
        var ownerXid = Guid.NewGuid().ToString();
        var incrementAttempts = isRecoveryRequest || isDequeuedRequest ? 1 : 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var sql = $"""
            INSERT INTO {_schemaPrefix}workflow_status {StatusInsertColumnsAndValues}
            ON CONFLICT (workflow_uuid) DO UPDATE SET
                -- Saturated: see RecoveryAttemptCount.
                recovery_attempts = CASE
                    WHEN workflow_status.status NOT IN ('ENQUEUED', 'DELAYED')
                    THEN {RecoveryAttemptCount.IncrementedSql("workflow_status.recovery_attempts", "@IncrementAttempts")}
                    ELSE workflow_status.recovery_attempts
                END,
                updated_at = @Now,
                executor_id = CASE
                    WHEN workflow_status.status NOT IN ('ENQUEUED', 'DELAYED')
                    THEN @ExecutorId
                    ELSE workflow_status.executor_id
                END,
                -- A recovery or dequeue of a PENDING workflow that holds no token (a resumed or a legacy row) installs
                -- this execution's. This update is kept only when that token went in: on any other existing row (one
                -- that holds a token, a finished, cancelled or dead-lettered one) the start below rolls it back,
                -- attempts and executor too. A recovery returns a held row to its queue first (clearing the token), and
                -- the queue's claim takes it.
                owner_xid = CASE
                    WHEN @IncrementAttempts = 1 AND workflow_status.status = 'PENDING' AND workflow_status.owner_xid IS NULL
                    THEN @OwnerXid
                    ELSE workflow_status.owner_xid
                END
            RETURNING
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

        var p = StatusInsertParameters(initStatus, ownerXid, now);
        p.Add("IncrementAttempts", incrementAttempts);

        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);

        WorkflowInitResult? result = null;
        Exception? toThrow = null;
        bool finalised = false;

        try
        {
            var row = await connection.QuerySingleOrDefaultAsync<InitResultRow>(
                new CommandDefinition(sql, p, transaction: tx, cancellationToken: ct));

            if (row is null)
                throw new InvalidOperationException($"InitWorkflowStatus returned no row for workflow {initStatus.WorkflowId}");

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

            // Another execution's row, whose token this call did not install: left exactly as it was (the upsert's
            // update is rolled back, attempts and executor too). A plain start never runs it, and a recovery or dequeue
            // start runs only a row it took.
            if (row.OwnerXid != ownerXid)
            {
                if (workflowState == WorkflowState.MaxRecoveryAttemptsExceeded)
                {
                    await tx.RollbackAsync(ct);
                    finalised = true;
                    // Dead-lettered earlier, by an execution whose limit the row does not store: unknown here.
                    toThrow = new DbosMaxRecoveryAttemptsExceededException(initStatus.WorkflowId);
                }
                else
                {
                    await tx.RollbackAsync(ct);
                    finalised = true;
                    result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, false, row.Serialization);
                }
            }
            else if (row.RecoveryAttempts > (long)maxRetries + 1) // in long: int.MaxValue + 1 would wrap
            {
                // Dead-lettered with its queue kept (as Java's WorkflowDAO.deadLetterWorkflows), so a resume puts it
                // back on that queue; it has no owner any more. Under this call's token: the exception says the row
                // was dead-lettered only when this write took.
                var markSql = $"""
                    UPDATE {_schemaPrefix}workflow_status
                    SET status = @MaxStatus, deduplication_id = NULL, started_at_epoch_ms = NULL, owner_xid = NULL
                    WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid
                    """;
                var marked = await connection.ExecuteAsync(new CommandDefinition(markSql,
                    new { MaxStatus = WorkflowState.MaxRecoveryAttemptsExceeded.ToDbString(), WorkflowId = initStatus.WorkflowId, OwnerXid = ownerXid },
                    transaction: tx, cancellationToken: ct));
                finalised = true;
                if (marked == 1)
                {
                    await tx.CommitAsync(ct);
                    toThrow = new DbosMaxRecoveryAttemptsExceededException(initStatus.WorkflowId, maxRetries);
                }
                else
                {
                    await tx.RollbackAsync(ct);
                    result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, false, row.Serialization);
                }
            }
            else
            {
                await tx.CommitAsync(ct);
                finalised = true;
                result = new WorkflowInitResult(workflowState, row.DeadlineEpochMs, true, row.Serialization)
                {
                    OwnerXid = row.OwnerXid,
                };
            }
        }
        catch (NpgsqlException npgsql) when (npgsql.SqlState == "23505")
        {
            if (!finalised) { try { await tx.RollbackAsync(ct); } catch { /* ignore */ } }
            throw new DbosQueueDuplicatedException(
                initStatus.WorkflowId,
                initStatus.QueueName ?? string.Empty,
                initStatus.DeduplicationId ?? string.Empty);
        }
        catch
        {
            if (!finalised) { try { await tx.RollbackAsync(ct); } catch { /* ignore */ } }
            throw;
        }

        if (toThrow is not null) throw toThrow;
        return result!;
    }

    // ── Stubbed operations ────────────────────────────────────────────────────

    public override Task<IReadOnlyList<WorkflowAggregateRow>> GetWorkflowAggregatesAsync(GetWorkflowAggregatesInput input, CancellationToken ct = default) =>
        throw new NotImplementedException();

    // READ COMMITTED, as a start: the fence's row lock (FOR NO KEY UPDATE, as a step record's owner check takes it)
    // orders this start against every other writer of the parent's row.
    protected override async Task<ChildStartSession> BeginChildStartAsync(CancellationToken ct)
    {
        var connection = _connectionFactory();
        try
        {
            await connection.OpenAsync(ct);
            var tx = await connection.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
            return new PostgresChildStartSession(connection, tx, _schemaPrefix);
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
        var sql = $"""
            UPDATE {_schemaPrefix}workflow_status
               SET status = @Enqueued
             WHERE status = @Delayed
               AND delay_until_epoch_ms <= @NowMs
            """;

        await using var connection = _connectionFactory();
        await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            Enqueued = WorkflowStateExtensions.ToDbString(WorkflowState.Enqueued),
            Delayed = WorkflowStateExtensions.ToDbString(WorkflowState.Delayed),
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
            FROM {_schemaPrefix}workflow_status p
            LEFT JOIN {_schemaPrefix}operation_outputs o ON o.workflow_uuid = p.workflow_uuid AND o.function_id = @FunctionId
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
            FROM {_schemaPrefix}workflow_status p
            LEFT JOIN {_schemaPrefix}workflow_status c ON c.workflow_uuid = @ChildId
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
        // One statement. FOR NO KEY UPDATE waits for a concurrent claim of the parent's row to commit and then reads the owner it
        // installed, so the fence and the insert cannot be split by another writer (as a step's record).
        var sql = $"""
            WITH owner AS (
                SELECT 1 FROM {_schemaPrefix}workflow_status
                WHERE workflow_uuid = @WorkflowId AND status = 'PENDING' AND owner_xid = @OwnerXid
                FOR NO KEY UPDATE
            )
            INSERT INTO {_schemaPrefix}operation_outputs
                (workflow_uuid, function_id, function_name, output, error, child_workflow_id, started_at_epoch_ms, completed_at_epoch_ms, serialization)
            SELECT
                @WorkflowId, @FunctionId, @FunctionName, @Output, @Error, @ChildWorkflowId, @StartedAt, @CompletedAt, @Serialization
            WHERE EXISTS (SELECT 1 FROM owner)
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
