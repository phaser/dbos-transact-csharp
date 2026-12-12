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
    : ChildStartSession
{
    private bool _committed;

    // The immediate transaction holds the write lock from its BEGIN: the row read here stays as read until the commit.
    protected override Task<ParentRow?> LockParentAsync(string parentWorkflowId, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<ParentRow?>(new CommandDefinition("""
            SELECT status AS Status, owner_xid AS OwnerXid
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """, new { WorkflowId = parentWorkflowId }, transaction, cancellationToken: ct));

    protected override Task<OperationRow?> ReadOperationAsync(string workflowId, int functionId, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<OperationRow?>(new CommandDefinition("""
            SELECT function_name AS FunctionName, child_workflow_id AS ChildWorkflowId, error AS Error,
                   serialization AS Serialization
            FROM operation_outputs
            WHERE workflow_uuid = @WorkflowId AND function_id = @FunctionId
            """, new { WorkflowId = workflowId, FunctionId = functionId }, transaction, cancellationToken: ct));

    protected override async Task<bool> TryInsertChildAsync(
        WorkflowStatusInternal initStatus, string ownerXid, long nowEpochMs, CancellationToken ct) =>
        await connection.ExecuteAsync(new CommandDefinition(
            SqliteWorkflowDao.StatusInsertSql, SqliteWorkflowDao.StatusInsertParameters(initStatus, ownerXid, nowEpochMs),
            transaction, cancellationToken: ct)) == 1;

    protected override Task<ChildRow?> ReadChildAsync(string childWorkflowId, CancellationToken ct) =>
        connection.QuerySingleOrDefaultAsync<ChildRow?>(new CommandDefinition("""
            SELECT name AS WorkflowName, class_name AS ClassName, config_name AS InstanceName, status AS Status,
                   owner_xid AS OwnerXid, workflow_deadline_epoch_ms AS DeadlineEpochMs, serialization AS Serialization
            FROM workflow_status
            WHERE workflow_uuid = @WorkflowId
            """, new { WorkflowId = childWorkflowId }, transaction, cancellationToken: ct));

    protected override Task InsertOperationAsync(StepResult operation, long nowEpochMs, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO operation_outputs
                (workflow_uuid, function_id, function_name, output, error, child_workflow_id,
                 started_at_epoch_ms, completed_at_epoch_ms, serialization)
            VALUES (@WorkflowId, @FunctionId, @FunctionName, NULL, @Error, @ChildWorkflowId, @Now, @Now, @Serialization)
            """, new
        {
            operation.WorkflowId,
            FunctionId = operation.StepId,
            operation.FunctionName,
            operation.Error,
            operation.ChildWorkflowId,
            Now = nowEpochMs,
            operation.Serialization,
        }, transaction, cancellationToken: ct));

    protected override async Task CommitAsync(CancellationToken ct)
    {
        await transaction.CommitAsync(ct);
        _committed = true;
    }

    public override async ValueTask DisposeAsync()
    {
        try
        {
            if (!_committed)
                await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (DbException)
        {
            // The rollback failed: closing the connection ends the transaction.
        }
        catch (InvalidOperationException)
        {
            // The transaction already ended (a failed commit).
        }
        finally
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
