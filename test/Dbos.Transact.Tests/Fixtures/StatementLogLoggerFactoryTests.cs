using Dapper;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Npgsql;

namespace Dbos.Transact.Tests.Fixtures;

// The PostgreSQL statement counter of the DC-13 tests: each command a data source executes is logged once, inside a
// transaction too, and only that data source's; through a system database, one status read is one keyed statement.
[Collection("Postgres")]
public sealed class StatementLogLoggerFactoryTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_statement_log_test";

    private readonly PostgresFixture _fixture;

    public StatementLogLoggerFactoryTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema).RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private NpgsqlDataSource LoggedDataSource(StatementLog log) =>
        new NpgsqlDataSourceBuilder(_fixture.ConnectionString).UseLoggerFactory(new StatementLogLoggerFactory(log)).Build();

    [Fact]
    public async Task EachCommandIsLoggedOnceInsideATransactionToo()
    {
        var log = new StatementLog();
        var other = new StatementLog();
        await using var dataSource = LoggedDataSource(log);
        await using var otherSource = LoggedDataSource(other);
        await using var connection = await dataSource.OpenConnectionAsync();
        log.Clear();

        await using (var tx = await connection.BeginTransactionAsync())
        {
            Assert.Equal(1, await connection.ExecuteScalarAsync<int>("SELECT 1", transaction: tx));
            await using (var command = new NpgsqlCommand("SELECT 2", connection, tx))
                await command.ExecuteNonQueryAsync();
            Assert.Equal([3], await connection.QueryAsync<int>("SELECT 3", transaction: tx));
            await tx.CommitAsync();
        }

        Assert.Equal(["SELECT 1", "SELECT 2", "SELECT 3"], log.Statements);
        Assert.Empty(other.Statements);
    }

    [Fact]
    public async Task ThroughASystemDatabaseOneStatusReadIsOneKeyedStatement()
    {
        var log = new StatementLog();
        await using var db = new PostgresSystemDatabase(LoggedDataSource(log), Schema, ownsDataSource: true, DbosJsonSerializer.Instance);

        Assert.Null(await db.GetWorkflowStatusAsync("does-not-exist"));

        var statement = Assert.Single(log.Statements);
        Assert.Contains("workflow_uuid", statement, StringComparison.Ordinal);
    }
}
