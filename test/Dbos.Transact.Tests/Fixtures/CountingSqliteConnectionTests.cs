using Dapper;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Fixtures;

// The SQLite statement counter of the DC-13 tests: each execution logged once, whichever way it is run (Dapper's
// query, ExecuteNonQuery, ExecuteScalar), inside a transaction too; and through a system database, one status read is
// one keyed statement.
public sealed class CountingSqliteConnectionTests : IAsyncLifetime, IDisposable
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
    public async Task EachExecutionIsLoggedOnceInsideATransactionToo()
    {
        var log = new StatementLog();
        await using var connection = new CountingSqliteConnection(_fixture.ConnectionString, log);
        await connection.OpenAsync();
        log.Clear();

        await using (var tx = connection.BeginTransaction())
        {
            Assert.Equal(1L, await connection.ExecuteScalarAsync<long>("SELECT 1", transaction: tx));
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT 2";
                await command.ExecuteNonQueryAsync();
            }
            Assert.Equal([3L], await connection.QueryAsync<long>("SELECT 3", transaction: tx));
            await tx.CommitAsync();
        }

        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], log.Statements);
    }

    [Fact]
    public async Task ThroughASystemDatabaseOneStatusReadIsOneKeyedStatement()
    {
        var log = new StatementLog();
        var db = new TrackingSqliteSystemDatabase(_fixture.ConnectionString, DbosJsonSerializer.Instance, log);

        Assert.Null(await db.GetWorkflowStatusAsync("does-not-exist"));

        var statement = Assert.Single(log.Statements);
        Assert.Contains("workflow_uuid", statement, StringComparison.Ordinal);
    }
}
