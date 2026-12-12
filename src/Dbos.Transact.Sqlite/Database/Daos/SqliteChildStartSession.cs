using System.Data.Common;
using Dapper;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Sqlite.Database.Daos;

/// <summary>
/// SQLite statements of a child start (<see cref="ChildStartSession" />), all in one immediate transaction, each
/// command enlisted in it.
/// </summary>
internal sealed class SqliteChildStartSession(DbConnection connection, DbTransaction transaction)
    : ChildStartSession(connection, transaction)
{
    // The immediate transaction holds the write lock from its BEGIN: the row read here stays as read until the commit.
    protected override Task<ParentRow?> LockParentAsync(string parentWorkflowId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<ParentRow?>(new CommandDefinition("""
            SELECT status AS Status, owner_xid AS OwnerXid
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """, new { WorkflowId = parentWorkflowId }, Transaction, cancellationToken: ct));

    protected override Task<OperationRow?> ReadOperationAsync(string workflowId, int functionId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<OperationRow?>(new CommandDefinition("""
            SELECT function_name AS FunctionName, child_workflow_id AS ChildWorkflowId, output AS Output, error AS Error,
                   serialization AS Serialization
            FROM operation_outputs
            WHERE workflow_uuid = @WorkflowId AND function_id = @FunctionId
            """, new { WorkflowId = workflowId, FunctionId = functionId }, Transaction, cancellationToken: ct));

    protected override async Task<bool> TryInsertChildAsync(
        WorkflowStatusInternal initStatus, string ownerXid, long nowEpochMs, CancellationToken ct) =>
        await Connection.ExecuteAsync(new CommandDefinition(
            SqliteWorkflowDao.StatusInsertSql, SqliteWorkflowDao.StatusInsertParameters(initStatus, ownerXid, nowEpochMs),
            Transaction, cancellationToken: ct)) == 1;

    protected override Task<ChildRow?> ReadChildAsync(string childWorkflowId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<ChildRow?>(new CommandDefinition("""
            SELECT name AS WorkflowName, class_name AS ClassName, config_name AS InstanceName, status AS Status,
                   owner_xid AS OwnerXid, workflow_deadline_epoch_ms AS DeadlineEpochMs, serialization AS Serialization
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """, new { WorkflowId = childWorkflowId }, Transaction, cancellationToken: ct));

    protected override Task<string?> ReadDeduplicationHolderAsync(
        string queueName, string deduplicationId, CancellationToken ct) =>
        Connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT workflow_uuid
            FROM workflow_status
            WHERE queue_name = @QueueName AND deduplication_id = @DeduplicationId
            """, new { QueueName = queueName, DeduplicationId = deduplicationId }, Transaction, cancellationToken: ct));

    protected override Task InsertOperationAsync(StepResult operation, long nowEpochMs, CancellationToken ct) =>
        Connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO operation_outputs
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
