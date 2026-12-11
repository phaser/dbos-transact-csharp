using Dbos.Transact.Database;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Tests.Fixtures;
using Npgsql;

namespace Dbos.Transact.Tests.Execution;

[Collection("Postgres")]
public sealed class PostgresSchedulerServiceTests : IClassFixture<PostgresFixture>
{
    // A scheduler fires every active schedule in its schema, so each test gets its own schema: a schedule that an
    // earlier test left would fire into the next one. xUnit makes a new instance per test, so this differs per test.
    private readonly string _schema = $"dbos_sched_svc_pg_test_{Guid.NewGuid():N}";

    private readonly PostgresFixture _fixture;

    public PostgresSchedulerServiceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<SystemDatabase> CreateAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, _schema);
        await mgr.RunAsync();
        return new PostgresSystemDatabase(_fixture.ConnectionString, _schema);
    }

    [Fact]
    public async Task DbSchedule_FiresAndUpdatesLastFiredAt()
    {
        await using var db = await CreateAsync();
        await SchedulerServiceTests.DbSchedule_FiresAndUpdatesLastFiredAt(db);
    }

    [Fact]
    public async Task PausedScheduler_DoesNotFire()
    {
        await using var db = await CreateAsync();
        await SchedulerServiceTests.PausedScheduler_DoesNotFire(db);
    }

    [Fact]
    public async Task DeactivatedSchedule_StopsFiring()
    {
        await using var db = await CreateAsync();
        await SchedulerServiceTests.DeactivatedSchedule_StopsFiring(db);
    }

    [Fact]
    public async Task AnnotatedSchedule_Fires()
    {
        await using var db = await CreateAsync();
        await SchedulerServiceTests.AnnotatedSchedule_Fires(db);
    }
}
