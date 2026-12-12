using Dbos.Transact.Migrations;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Database.Daos;

public sealed class SqliteQueuesDaoTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    private SqliteSystemDatabase OpenDb() => new(_fixture.ConnectionString);

    [Fact]
    public async Task AClaimMatchesItsRowAmong1024RegisteredWorkflows()
    {
        await using var db = OpenDb();
        await QueuesDaoTests.AClaimMatchesItsRowAmong1024RegisteredWorkflows(db);
    }

    [Fact]
    public async Task AClaimStopsADeadlineAtTheLastOneADateTimeOffsetHolds()
    {
        await using var db = OpenDb();
        await QueuesDaoTests.AClaimStopsADeadlineAtTheLastOneADateTimeOffsetHolds(db);
    }
}
