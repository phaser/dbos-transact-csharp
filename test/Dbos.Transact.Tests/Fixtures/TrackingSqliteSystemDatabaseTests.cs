using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Fixtures;

public class TrackingSqliteSystemDatabaseTests
{
    [Fact]
    public async Task RecordsItsStartAndItsDisposalAndReadsTheDatabase()
    {
        var fixture = new SqliteFixture(SqliteFixture.Mode.File);
        await fixture.InitializeAsync();
        try
        {
            await using (var conn = new SqliteConnection(fixture.ConnectionString))
                await new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite).RunAsync();

            var db = new TrackingSqliteSystemDatabase(fixture.ConnectionString, DbosJsonSerializer.Instance);
            Assert.False(db.Started);
            await db.StartAsync();
            Assert.True(db.Started);

            Assert.Null(await db.GetWorkflowStatusAsync("does-not-exist"));

            Assert.False(db.Disposed);
            await db.DisposeAsync();
            Assert.True(db.Disposed);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
