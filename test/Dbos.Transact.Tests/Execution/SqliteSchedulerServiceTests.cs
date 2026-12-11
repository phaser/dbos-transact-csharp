using Dbos.Transact.Database;
using Dbos.Transact.Migrations;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Execution;

public sealed class SqliteSchedulerServiceTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteFixture _fixture = new(SqliteFixture.Mode.File);

    public Task InitializeAsync() => _fixture.InitializeAsync();
    public Task DisposeAsync() => _fixture.DisposeAsync();
    public void Dispose() { _fixture.Dispose(); GC.SuppressFinalize(this); }

    private async Task<SystemDatabase> CreateAsync()
    {
        await using var conn = new SqliteConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Sqlite);
        await mgr.RunAsync();
        return new SqliteSystemDatabase(_fixture.ConnectionString);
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
