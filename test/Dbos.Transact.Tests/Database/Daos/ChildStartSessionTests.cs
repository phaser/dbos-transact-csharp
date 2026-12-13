using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Database.Daos;

// The end of a child start's session, which both dialects share: an uncommitted transaction is rolled back, and the
// connection is closed whatever the rollback or the transaction's disposal throws.
public sealed class ChildStartSessionTests
{
    [Fact]
    public async Task ADisposalWithoutACommitRollsBackAndClosesTheConnection()
    {
        var connection = new RecordingConnection();
        var transaction = new RecordingTransaction(connection);

        await new BareSession(connection, transaction).DisposeAsync();

        Assert.Equal(["rollback", "dispose"], transaction.Calls);
        Assert.True(connection.WasDisposed);
    }

    [Fact]
    public async Task ADisposalAfterTheCommitDoesNotRollBack()
    {
        var connection = new RecordingConnection();
        var transaction = new RecordingTransaction(connection);
        var session = new BareSession(connection, transaction);

        await session.CommitAsync(CancellationToken.None);
        await session.DisposeAsync();

        Assert.Equal(["commit", "dispose"], transaction.Calls);
        Assert.True(connection.WasDisposed);
    }

    // A rollback that fails because the connection broke, or because the transaction already ended, is not an error of
    // the disposal.
    [Theory]
    [InlineData("database")]
    [InlineData("ended")]
    public async Task AFailedRollbackStillDisposesTheTransactionAndClosesTheConnection(string fault)
    {
        var connection = new RecordingConnection();
        var transaction = new RecordingTransaction(connection)
        {
            RollbackFault = fault == "database" ? new BrokenConnectionException() : new InvalidOperationException("ended"),
        };

        await new BareSession(connection, transaction).DisposeAsync();

        Assert.Equal(["rollback", "dispose"], transaction.Calls);
        Assert.True(connection.WasDisposed);
    }

    [Fact]
    public async Task TheConnectionIsClosedWhenTheTransactionsDisposalThrows()
    {
        var connection = new RecordingConnection();
        var fault = new TimeoutException("the transaction's disposal failed");
        var transaction = new RecordingTransaction(connection) { DisposeFault = fault };

        var thrown = await Assert.ThrowsAsync<TimeoutException>(() => new BareSession(connection, transaction).DisposeAsync().AsTask());

        Assert.Same(fault, thrown);
        Assert.Equal(["rollback", "dispose"], transaction.Calls);
        Assert.True(connection.WasDisposed);
    }
}

#pragma warning disable CA1812 // instantiated by the tests above
file sealed class BareSession(DbConnection connection, DbTransaction transaction) : ChildStartSession(connection, transaction)
{
    protected internal override Task<ParentRow?> LockParentAsync(string parentWorkflowId, CancellationToken ct) =>
        throw new NotSupportedException();

    protected internal override Task<OperationRow?> ReadOperationAsync(string workflowId, int functionId, CancellationToken ct) =>
        throw new NotSupportedException();

    protected internal override Task<bool> TryInsertChildAsync(
        WorkflowStatusInternal initStatus, string ownerXid, long nowEpochMs, CancellationToken ct) =>
        throw new NotSupportedException();

    protected internal override Task<ChildRow?> ReadChildAsync(string childWorkflowId, CancellationToken ct) =>
        throw new NotSupportedException();

    protected internal override Task<ChildRow?> ReadInsertConflictAsync(
        string childWorkflowId, string? queueName, string? deduplicationId, CancellationToken ct) =>
        throw new NotSupportedException();

    protected internal override Task InsertOperationAsync(StepResult operation, long nowEpochMs, CancellationToken ct) =>
        throw new NotSupportedException();
}

file sealed class RecordingConnection : DbConnection
{
    public bool WasDisposed { get; private set; }

    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => string.Empty;

    public override string DataSource => string.Empty;

    public override string ServerVersion => string.Empty;

    public override ConnectionState State => ConnectionState.Open;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close()
    {
    }

    public override void Open()
    {
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        WasDisposed = true;
        base.Dispose(disposing);
    }
}

file sealed class RecordingTransaction(DbConnection connection) : DbTransaction
{
    public List<string> Calls { get; } = [];

    public Exception? RollbackFault { get; init; }

    public Exception? DisposeFault { get; init; }

    public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

    protected override DbConnection DbConnection => connection;

    public override void Commit() => Calls.Add("commit");

    public override void Rollback()
    {
        Calls.Add("rollback");
        if (RollbackFault is { } fault)
            throw fault;
    }

    protected override void Dispose(bool disposing)
    {
        Calls.Add("dispose");
        if (DisposeFault is { } fault)
            throw fault;
        base.Dispose(disposing);
    }
}

file sealed class BrokenConnectionException : DbException
{
    public BrokenConnectionException() : base("the connection broke")
    {
    }
}
#pragma warning restore CA1812
