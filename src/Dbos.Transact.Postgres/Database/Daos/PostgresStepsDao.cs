using System.Data;
using System.Data.Common;
using Dapper;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Postgres.Database.Daos;

/// <summary>
/// PostgreSQL-backed implementation of <see cref="StepsDao"/>.
/// </summary>
public sealed class PostgresStepsDao : StepsDao
{
    private readonly Func<DbConnection> _connectionFactory;
    private readonly string _schemaPrefix;

    public PostgresStepsDao(Func<DbConnection> connectionFactory, string schema)
    {
        _connectionFactory = connectionFactory;
        _schemaPrefix = string.IsNullOrEmpty(schema) ? string.Empty : $"\"{schema}\".";
    }

    public override async Task<StepResult> CheckStepExecutionTxnAsync(
        IDbConnection connection,
        string workflowId,
        int functionId,
        string functionName,
        CancellationToken ct = default)
    {
        // Check workflow status first
        var statusSql = $"SELECT status FROM {_schemaPrefix}workflow_status WHERE workflow_uuid = @WorkflowId";
        var status = await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(statusSql, new { WorkflowId = workflowId }, cancellationToken: ct));

        if (status is null)
            throw new DbosNonExistentWorkflowException(workflowId);

        if (string.Equals(status, "CANCELLED", StringComparison.OrdinalIgnoreCase))
            throw new DbosWorkflowCancelledException($"Workflow {workflowId} is cancelled. Aborting step.");

        // Check for existing recorded step output
        var outputSql = $"""
            SELECT output         AS Output,
                   error          AS Error,
                   function_name  AS FunctionName,
                   serialization  AS Serialization
            FROM {_schemaPrefix}operation_outputs
            WHERE workflow_uuid = @WorkflowId AND function_id = @FunctionId
            """;

        var row = await connection.QuerySingleOrDefaultAsync<StepOutputRow>(
            new CommandDefinition(outputSql, new { WorkflowId = workflowId, FunctionId = functionId }, cancellationToken: ct));

        if (row is null)
            return new StepResult(workflowId, functionId, functionName);

        if (!string.Equals(functionName, row.FunctionName, StringComparison.Ordinal))
            throw new DbosUnexpectedStepException(workflowId, functionId, functionName, row.FunctionName ?? string.Empty);

        return new StepResult(workflowId, functionId, row.FunctionName ?? functionName,
            Output: row.Output, Error: row.Error, Serialization: row.Serialization);
    }

    public override async Task RecordStepResultTxnAsync(
        IDbConnection connection,
        StepResult result,
        long startTimeEpochMs,
        long endTimeEpochMs,
        string? ownerXid,
        CancellationToken ct = default)
    {
        // One statement. FOR NO KEY UPDATE waits for a concurrent claim of the workflow row to commit and then reads
        // the owner it installed, so the check and the insert cannot be split by another writer (as Java's checkOwner).
        var sql = $"""
            WITH owner AS (
                SELECT 1 FROM {_schemaPrefix}workflow_status
                WHERE workflow_uuid = @WorkflowId AND owner_xid = @OwnerXid::text AND status = 'PENDING'
                FOR NO KEY UPDATE
            )
            INSERT INTO {_schemaPrefix}operation_outputs
                (workflow_uuid, function_id, function_name, output, error, child_workflow_id, started_at_epoch_ms, completed_at_epoch_ms, serialization)
            SELECT
                @WorkflowId, @FunctionId, @FunctionName, @Output, @Error, @ChildWorkflowId, @StartedAt, @CompletedAt, @Serialization
            WHERE @OwnerXid::text IS NULL OR EXISTS (SELECT 1 FROM owner)
            ON CONFLICT (workflow_uuid, function_id) DO NOTHING
            """;

        var inserted = await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            WorkflowId = result.WorkflowId,
            FunctionId = result.StepId,
            FunctionName = result.FunctionName,
            Output = result.Output,
            Error = result.Error,
            ChildWorkflowId = result.ChildWorkflowId,
            StartedAt = startTimeEpochMs,
            CompletedAt = endTimeEpochMs,
            Serialization = result.Serialization,
            OwnerXid = ownerXid,
        }, cancellationToken: ct));

        // Nothing inserted: the step was already recorded, or this execution no longer owns the workflow (claimed again,
        // cancelled or finished).
        if (inserted == 0 && ownerXid is not null)
        {
            var owner = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                $"SELECT owner_xid FROM {_schemaPrefix}workflow_status WHERE workflow_uuid = @WorkflowId AND status = 'PENDING'",
                new { WorkflowId = result.WorkflowId }, cancellationToken: ct));
            if (owner != ownerXid)
                throw new DbosWorkflowOwnershipLostException(result.WorkflowId);
        }
    }

    public override async Task<IReadOnlyList<StepInfo>> ListWorkflowStepsAsync(
        string workflowId, bool loadOutput, int? limit, int? offset, CancellationToken ct = default)
    {
        var sql = new System.Text.StringBuilder($"""
            SELECT function_id          AS FunctionId,
                   function_name        AS FunctionName,
                   output               AS Output,
                   error                AS Error,
                   child_workflow_id    AS ChildWorkflowId,
                   started_at_epoch_ms  AS StartedAt,
                   serialization        AS Serialization
            FROM {_schemaPrefix}operation_outputs
            WHERE workflow_uuid = @WorkflowId
            ORDER BY function_id
            """);

        var parameters = new DynamicParameters();
        parameters.Add("WorkflowId", workflowId);

        if (limit.HasValue)
        {
            sql.Append(" LIMIT @Limit");
            parameters.Add("Limit", limit.Value);
        }
        if (offset.HasValue)
        {
            sql.Append(" OFFSET @Offset");
            parameters.Add("Offset", offset.Value);
        }

        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        var rows = await connection.QueryAsync<StepOutputRow>(
            new CommandDefinition(sql.ToString(), parameters, cancellationToken: ct));

        return rows.Select(r => new StepInfo(
            r.FunctionId ?? 0,
            r.FunctionName ?? string.Empty,
            loadOutput ? r.Output : null,
            r.Error is not null ? new ErrorResult(null, null, r.Error, r.Serialization, null) : null,
            r.ChildWorkflowId,
            r.StartedAt.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(r.StartedAt.Value) : null,
            null,
            r.Serialization)).ToList();
    }

    public override async Task SleepAsync(string workflowId, int functionId, TimeSpan duration, CancellationToken ct = default)
    {
        // Sleep is recorded as a step with no output; the actual delay is handled by the executor
        var sql = $"""
            INSERT INTO {_schemaPrefix}operation_outputs
                (workflow_uuid, function_id, function_name, started_at_epoch_ms, completed_at_epoch_ms)
            VALUES
                (@WorkflowId, @FunctionId, 'DBOS.sleep', @StartedAt, @CompletedAt)
            ON CONFLICT (workflow_uuid, function_id) DO NOTHING
            """;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await using var connection = _connectionFactory();
        await connection.OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(sql, new
        {
            WorkflowId = workflowId,
            FunctionId = functionId,
            StartedAt = now,
            CompletedAt = now + (long)duration.TotalMilliseconds,
        }, cancellationToken: ct));
    }

    private sealed class StepOutputRow
    {
        public int? FunctionId { get; set; }
        public string? FunctionName { get; set; }
        public string? Output { get; set; }
        public string? Error { get; set; }
        public string? ChildWorkflowId { get; set; }
        public long? StartedAt { get; set; }
        public string? Serialization { get; set; }
    }
}
