using System.Data.Common;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Database.Daos;

/// <summary>
/// The transaction of one child start, opened by a dialect (<see cref="WorkflowDao.BeginChildStartAsync" />): the
/// statements it needs, each run in that transaction. The rules that use them are
/// <see cref="WorkflowDao.StartChildWorkflowAsync" />'s, the same for every dialect. Disposing it without
/// <see cref="CommitAsync" /> rolls everything back, and closes the connection whatever the rollback or the
/// transaction's disposal throws.
/// </summary>
public abstract class ChildStartSession : IAsyncDisposable
{
    private bool _committed;

    /// <param name="connection">An open connection, which the session owns from here on.</param>
    /// <param name="transaction">The connection's transaction, which every statement of the session runs in.</param>
    protected ChildStartSession(DbConnection connection, DbTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        Connection = connection;
        Transaction = transaction;
    }

    /// <summary>The session's connection.</summary>
    protected DbConnection Connection { get; }

    /// <summary>The session's transaction.</summary>
    protected DbTransaction Transaction { get; }
    /// <summary>The parent's row as the fence reads it.</summary>
    public sealed record ParentRow(string Status, string? OwnerXid);

    /// <summary>What the parent recorded at one function ID.</summary>
    public sealed record OperationRow(
        string FunctionName, string? ChildWorkflowId, string? Output, string? Error, string? Serialization);

    /// <summary>A workflow's row as a start reads it: the child's, or the one that holds its deduplication ID.</summary>
    public sealed record ChildRow(
        string WorkflowId,
        string WorkflowName,
        string? ClassName,
        string? InstanceName,
        string Status,
        string? OwnerXid,
        long? DeadlineEpochMs,
        string? Serialization);

    /// <summary>
    /// Reads the parent's row and holds it until the transaction ends, so that no other writer (a cancel, a recovery, a
    /// new claim) changes its status or owner token before the start commits. Null when the row is gone.
    /// </summary>
    protected internal abstract Task<ParentRow?> LockParentAsync(string parentWorkflowId, CancellationToken ct);

    /// <summary>What the parent recorded at <paramref name="functionId" />, or null.</summary>
    protected internal abstract Task<OperationRow?> ReadOperationAsync(string workflowId, int functionId, CancellationToken ct);

    /// <summary>
    /// Inserts the child's row, PENDING (or ENQUEUED/DELAYED with a queue) under <paramref name="ownerXid" />, unless a
    /// row with its ID, or with its deduplication ID on its queue, is there; a row that is there is never changed.
    /// Returns whether it inserted.
    /// </summary>
    protected internal abstract Task<bool> TryInsertChildAsync(
        WorkflowStatusInternal initStatus, string ownerXid, long nowEpochMs, CancellationToken ct);

    /// <summary>The child's row, or null.</summary>
    protected internal abstract Task<ChildRow?> ReadChildAsync(string childWorkflowId, CancellationToken ct);

    /// <summary>
    /// The row that kept an insert out, read in ONE statement (one snapshot): the row with
    /// <paramref name="childWorkflowId" /> when there is one, else the row that holds <paramref name="deduplicationId" />
    /// on <paramref name="queueName" /> (when both are given), else null. The ID's row wins also when it holds the
    /// deduplication ID itself, or appeared after the insert.
    /// </summary>
    protected internal abstract Task<ChildRow?> ReadInsertConflictAsync(
        string childWorkflowId, string? queueName, string? deduplicationId, CancellationToken ct);

    /// <summary>Inserts the parent's operation; a row already at its function ID is an error.</summary>
    protected internal abstract Task InsertOperationAsync(StepResult operation, long nowEpochMs, CancellationToken ct);

    /// <summary>Commits the transaction.</summary>
    protected internal async Task CommitAsync(CancellationToken ct)
    {
        await Transaction.CommitAsync(ct).ConfigureAwait(false);
        _committed = true;
    }

    /// <summary>
    /// Rolls back what was not committed, disposes the transaction and closes the connection: the connection is closed
    /// even when the transaction's disposal throws (which is then rethrown).
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            try
            {
                if (!_committed)
                    await Transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (DbException)
            {
                // The connection broke: the server rolls the transaction back.
            }
            catch (InvalidOperationException)
            {
                // The transaction already ended (a failed commit).
            }
            finally
            {
                await Transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await Connection.DisposeAsync().ConfigureAwait(false);
        }
        GC.SuppressFinalize(this);
    }
}
