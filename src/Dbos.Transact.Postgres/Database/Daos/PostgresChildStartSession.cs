using System.Data.Common;
using Dapper;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Postgres.Database.Daos;

/// <summary>
/// PostgreSQL statements of a child start (<see cref="ChildStartSession" />), all in one READ COMMITTED transaction.
/// </summary>
internal sealed class PostgresChildStartSession(DbConnection connection, DbTransaction transaction, string schemaPrefix)
    : ChildStartSession(connection, transaction)
{
    // FOR NO KEY UPDATE: a cancel, a recovery or a claim of the parent waits until this start commits or rolls back, and
    // this read waits for one in progress and then reads what it wrote.
    protected override Task<ParentRow?> LockParentAsync(string parentWorkflowId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<ParentRow?>(new CommandDefinition($"""
            SELECT status AS Status, owner_xid AS OwnerXid
            FROM {schemaPrefix}workflow_status
            WHERE workflow_uuid = @WorkflowId
            FOR NO KEY UPDATE
            """, new { WorkflowId = parentWorkflowId }, Transaction, cancellationToken: ct));

    protected override Task<OperationRow?> ReadOperationAsync(string workflowId, int functionId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<OperationRow?>(new CommandDefinition($"""
            SELECT function_name AS FunctionName, child_workflow_id AS ChildWorkflowId, output AS Output, error AS Error,
                   serialization AS Serialization
            FROM {schemaPrefix}operation_outputs
            WHERE workflow_uuid = @WorkflowId AND function_id = @FunctionId
            """, new { WorkflowId = workflowId, FunctionId = functionId }, Transaction, cancellationToken: ct));

    // ON CONFLICT DO NOTHING without a target: a row with the ID, and a row that holds the deduplication ID on the
    // queue (the partial unique index), each leave the insert undone, and neither row is touched.
    protected override async Task<bool> TryInsertChildAsync(
        WorkflowStatusInternal initStatus, string ownerXid, long nowEpochMs, CancellationToken ct) =>
        await Connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO {schemaPrefix}workflow_status {PostgresWorkflowDao.StatusInsertColumnsAndValues}
            ON CONFLICT DO NOTHING
            """, PostgresWorkflowDao.StatusInsertParameters(initStatus, ownerXid, nowEpochMs), Transaction,
            cancellationToken: ct)) == 1;

    protected override Task<ChildRow?> ReadChildAsync(string childWorkflowId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<ChildRow?>(new CommandDefinition($"""
            SELECT workflow_uuid AS WorkflowId, name AS WorkflowName, class_name AS ClassName, config_name AS InstanceName,
                   status AS Status, owner_xid AS OwnerXid, workflow_deadline_epoch_ms AS DeadlineEpochMs,
                   serialization AS Serialization
            FROM {schemaPrefix}workflow_status
            WHERE workflow_uuid = @WorkflowId
            """, new { WorkflowId = childWorkflowId }, Transaction, cancellationToken: ct));

    // Both keys in one statement: under READ COMMITTED each statement reads its own snapshot, so two reads could see a
    // row appear or go between them.
    protected override Task<ChildRow?> ReadInsertConflictAsync(
        string childWorkflowId, string? queueName, string? deduplicationId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<ChildRow?>(new CommandDefinition($"""
            SELECT workflow_uuid AS WorkflowId, name AS WorkflowName, class_name AS ClassName, config_name AS InstanceName,
                   status AS Status, owner_xid AS OwnerXid, workflow_deadline_epoch_ms AS DeadlineEpochMs,
                   serialization AS Serialization
            FROM {schemaPrefix}workflow_status
            WHERE workflow_uuid = @WorkflowId OR (queue_name = @QueueName AND deduplication_id = @DeduplicationId)
            ORDER BY CASE WHEN workflow_uuid = @WorkflowId THEN 0 ELSE 1 END
            LIMIT 1
            """, new { WorkflowId = childWorkflowId, QueueName = queueName, DeduplicationId = deduplicationId }, Transaction,
            cancellationToken: ct));

    protected override Task InsertOperationAsync(StepResult operation, long nowEpochMs, CancellationToken ct) =>
        Connection.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO {schemaPrefix}operation_outputs
                (workflow_uuid, function_id, function_name, output, error, child_workflow_id,
                 started_at_epoch_ms, completed_at_epoch_ms, serialization)
            VALUES (@WorkflowId, @FunctionId, @FunctionName, @Output, @Error, @ChildWorkflowId, @Now, @Now, @Serialization)
            """, new
        {
            operation.WorkflowId,
            FunctionId = operation.StepId,
            operation.FunctionName,
            operation.Output,
            operation.Error,
            operation.ChildWorkflowId,
            Now = nowEpochMs,
            operation.Serialization,
        }, Transaction, cancellationToken: ct));
}
