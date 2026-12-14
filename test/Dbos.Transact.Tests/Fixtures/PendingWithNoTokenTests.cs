using Dbos.Transact.Database;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Fixtures;

file static class PendingWithNoTokenScenarios
{
    // A started workflow, cancelled: the fixture makes it PENDING with no token. It refuses a row that is not CANCELLED,
    // and a cancelled one with a queue.
    public static async Task ACancelledRowBecomesPendingWithNoTokenAndNoOtherRowChanges(
        SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var id = $"pending-no-token-{Guid.NewGuid():N}";
        var row = new WorkflowStatusInternal(
            WorkflowId: id, WorkflowName: "RunAsync", ClassName: "AnyClass", InstanceName: null,
            QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
            AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: null,
            ExecutorId: "pending-no-token", AppVersion: "v", AppId: null, Timeout: null, Deadline: null,
            ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name);
        Assert.True((await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false)).ShouldExecuteOnThisExecutor);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingWithNoToken(id)); // PENDING with a token

        await db.CancelWorkflowsAsync([id]);
        await pendingWithNoToken(id);

        var claim = await db.GetWorkflowClaimAsync(id);
        Assert.Equal((WorkflowState.Pending, (string?)null), (claim!.Status, claim.OwnerXid));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingWithNoToken(id)); // PENDING already
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingWithNoToken("no-such-workflow"));

        var queued = $"pending-no-token-queued-{Guid.NewGuid():N}";
        await db.InitWorkflowStatusAsync(row with { WorkflowId = queued, QueueName = "a-queue" }, maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        await db.CancelWorkflowsAsync([queued]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pendingWithNoToken(queued));
        Assert.Equal(WorkflowState.Cancelled, (await db.GetWorkflowStatusAsync(queued))!.Status);
    }
}

[Collection("Postgres")]
public sealed class PostgresPendingWithNoTokenTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_pending_no_token_pg_test";
    private readonly PostgresFixture _fixture;

    public PostgresPendingWithNoTokenTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema).RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ACancelledRowBecomesPendingWithNoTokenAndNoOtherRowChanges()
    {
        await using var db = new PostgresSystemDatabase(_fixture.ConnectionString, Schema);
        await PendingWithNoTokenScenarios.ACancelledRowBecomesPendingWithNoTokenAndNoOtherRowChanges(
            db, id => PendingWithNoToken.OnPostgresAsync(_fixture.ConnectionString, Schema, id));
    }
}

public sealed class SqlitePendingWithNoTokenTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        await new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite).RunAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    public void Dispose()
    {
        _fixture.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ACancelledRowBecomesPendingWithNoTokenAndNoOtherRowChanges()
    {
        await using var db = new SqliteSystemDatabase(_fixture.ConnectionString);
        await PendingWithNoTokenScenarios.ACancelledRowBecomesPendingWithNoTokenAndNoOtherRowChanges(
            db, id => PendingWithNoToken.OnSqliteAsync(_fixture.ConnectionString, id));
    }
}
