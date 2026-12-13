using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Tests.Fixtures;
using Npgsql;

namespace Dbos.Transact.Tests.Database.Daos;

[Collection("Postgres")]
public sealed class PostgresQueuesDaoTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_queues_pg_test";

    private readonly PostgresFixture _fixture;

    public PostgresQueuesDaoTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private PostgresSystemDatabase OpenDb() => new(_fixture.ConnectionString, Schema);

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
