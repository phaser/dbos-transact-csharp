using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres;
using Dbos.Transact.Sqlite;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests;

// ── Test workflow types ───────────────────────────────────────────────────────

#pragma warning disable CA1812 // proxied/instantiated via reflection
file interface IDbosTestStepService
{
    [Step]
    Task<int> AddOneAsync(int value);
}

file sealed class DbosTestStepService : IDbosTestStepService
{
    public int InvocationCount { get; private set; }

    public Task<int> AddOneAsync(int value)
    {
        InvocationCount++;
        return Task.FromResult(value + 1);
    }
}

file interface IDbosTestWorkflowService
{
    Task<int> RunAsync(int n);
}

file sealed class DbosTestWorkflowService : IDbosTestWorkflowService
{
    private readonly IDbosTestStepService _steps;

    public DbosTestWorkflowService(IDbosTestStepService steps) => _steps = steps;

    [Workflow]
    public Task<int> RunAsync(int n) => _steps.AddOneAsync(n);
}
// A workflow that stops after its first step until the test lets it go. A "process" that never lets it go
// plays a process that died while the workflow was running.
file sealed class RestartGate
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

file interface IDbosRestartWorkflowService
{
    Task<int> RunAsync(int n);
}

file sealed class DbosRestartWorkflowService : IDbosRestartWorkflowService
{
    private readonly IDbosTestStepService _steps;
    private readonly RestartGate _gate;

    public DbosRestartWorkflowService(IDbosTestStepService steps, RestartGate gate)
    {
        _steps = steps;
        _gate = gate;
    }

    [Workflow]
    public async Task<int> RunAsync(int n)
    {
        var first = await _steps.AddOneAsync(n);
        _gate.Reached.TrySetResult();
        await _gate.Release.Task;
        return await _steps.AddOneAsync(first);
    }
}
#pragma warning restore CA1812

// ── Shared parameterized logic ────────────────────────────────────────────────

file static class DbosTestScenarios
{
    public static async Task FacadeRunsRegisteredWorkflowEndToEnd(DbosBuilder builder)
    {
        var stepImpl = new DbosTestStepService();

        await using var dbos = builder
            .WithOptions(o => o with { ExecutorId = "dbos-facade-test" })
            .Build();

        var stepProxy = dbos.RegisterProxy<IDbosTestStepService>(stepImpl);
        dbos.RegisterProxy<IDbosTestWorkflowService>(new DbosTestWorkflowService(stepProxy));

        await dbos.LaunchAsync();

        var handle = await dbos.StartWorkflowAsync<int>(
            workflowName: nameof(DbosTestWorkflowService.RunAsync),
            className: typeof(DbosTestWorkflowService).FullName,
            instanceName: null,
            args: [5]);

        var result = await handle.GetResultAsync();
        Assert.Equal(6, result);
        Assert.Equal(1, stepImpl.InvocationCount);

        var status = await dbos.GetWorkflowStatusAsync(handle.WorkflowId);
        Assert.NotNull(status);
        Assert.Equal(WorkflowState.Success, status!.Status);
    }

    public static async Task RegisterAfterLaunchThrows(DbosBuilder builder)
    {
        await using var dbos = builder.Build();
        await dbos.LaunchAsync();

        Assert.Throws<InvalidOperationException>(() => dbos.RegisterQueue(new Queue("late-queue")));
        Assert.Throws<InvalidOperationException>(() =>
            dbos.RegisterProxy<IDbosTestStepService>(new DbosTestStepService()));
    }

    public static async Task StartBeforeLaunchThrows(DbosBuilder builder)
    {
        await using var dbos = builder.Build();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dbos.StartWorkflowAsync<int>("anything", "anything", null, args: []));
    }

    public static async Task LaunchIsIdempotent(DbosBuilder builder)
    {
        await using var dbos = builder.Build();
        await dbos.LaunchAsync();
        await dbos.LaunchAsync();
        Assert.True(dbos.IsLaunched);
    }

    // A process starts a workflow and dies while it runs. A process with the same executor ID starts again.
    private static async Task<(Dbos Dbos, DbosTestStepService Steps)> LaunchRestartProcessAsync(
        DbosBuilder builder, string executorId, RestartGate gate, string? appVersion = null)
    {
        var steps = new DbosTestStepService();
        var dbos = builder.WithOptions(o => o with { ExecutorId = executorId, AppVersion = appVersion }).Build();
        var stepProxy = dbos.RegisterProxy<IDbosTestStepService>(steps);
        dbos.RegisterProxy<IDbosRestartWorkflowService>(new DbosRestartWorkflowService(stepProxy, gate));
        await dbos.LaunchAsync();
        return (dbos, steps);
    }

    private static async Task<string> StartAndKillAsync(DbosBuilder builder, string executorId, string? appVersion = null)
    {
        var gate = new RestartGate(); // never released: the workflow stays inside its first run
        var (dying, dyingSteps) = await LaunchRestartProcessAsync(builder, executorId, gate, appVersion);
        var handle = await dying.StartWorkflowAsync<int>(
            nameof(DbosRestartWorkflowService.RunAsync), typeof(DbosRestartWorkflowService).FullName, null, [5]);
        await gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, dyingSteps.InvocationCount);

        // The process dies here: the workflow never gets past the gate and its row stays PENDING.
        var status = await dying.GetWorkflowStatusAsync(handle.WorkflowId);
        await dying.DisposeAsync();
        Assert.Equal(WorkflowState.Pending, status!.Status);
        return handle.WorkflowId;
    }

    // The Postgres tests share one schema, and a launch resumes every PENDING workflow of its executor ID.
    // A fresh executor ID per test keeps the abandoned workflows of one test out of the next one.
    private static string NewExecutorId() => $"restart-test-{Guid.NewGuid():N}";

    public static async Task LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId);

        var released = new RestartGate();
        released.Release.SetResult();
        var (restarted, steps) = await LaunchRestartProcessAsync(newBuilder(), executorId, released);
        await using var _ = restarted;

        var result = await restarted.GetResultAsync<int>(workflowId).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(7, result);
        // The first step was recorded before the stop. Only the second one runs again.
        Assert.Equal(1, steps.InvocationCount);
        var status = await restarted.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Success, status!.Status);
    }

    public static async Task LaunchLeavesWorkflowsOfOtherAppVersionsAlone(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId, appVersion: "1.0.0");

        var released = new RestartGate();
        released.Release.SetResult();
        var (upgraded, steps) = await LaunchRestartProcessAsync(newBuilder(), executorId, released, "2.0.0");
        await using var _ = upgraded;

        await Task.Delay(TimeSpan.FromSeconds(1));
        var status = await upgraded.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        Assert.Equal(0, steps.InvocationCount);
    }

    public static async Task LaunchLeavesWorkflowsOfOtherExecutorsAlone(Func<DbosBuilder> newBuilder)
    {
        var workflowId = await StartAndKillAsync(newBuilder(), NewExecutorId());

        var released = new RestartGate();
        released.Release.SetResult();
        var (other, steps) = await LaunchRestartProcessAsync(newBuilder(), NewExecutorId(), released);
        await using var _ = other;

        await Task.Delay(TimeSpan.FromSeconds(1));
        var status = await other.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        Assert.Equal(0, steps.InvocationCount);
    }
}

// ── Postgres ──────────────────────────────────────────────────────────────────

[Collection("Postgres")]
public sealed class PostgresDbosTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_facade_pg_test";
    private readonly PostgresFixture _fixture;

    public PostgresDbosTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private DbosBuilder NewBuilder() =>
        Dbos.Builder("dbos-facade-pg-test")
            .WithOptions(o => o with { Migrate = false }) // migrations already applied above
            .UsePostgres(_fixture.ConnectionString, Schema);

    [Fact] public Task RunsRegisteredWorkflowEndToEnd() => DbosTestScenarios.FacadeRunsRegisteredWorkflowEndToEnd(NewBuilder());
    [Fact] public Task RegisterAfterLaunchThrows() => DbosTestScenarios.RegisterAfterLaunchThrows(NewBuilder());
    [Fact] public Task StartBeforeLaunchThrows() => DbosTestScenarios.StartBeforeLaunchThrows(NewBuilder());
    [Fact] public Task LaunchIsIdempotent() => DbosTestScenarios.LaunchIsIdempotent(NewBuilder());
    [Fact] public Task LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped() => DbosTestScenarios.LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherExecutorsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherExecutorsAlone(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherAppVersionsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherAppVersionsAlone(NewBuilder);
}

// ── SQLite ────────────────────────────────────────────────────────────────────

public sealed class SqliteDbosTests : IAsyncLifetime, IDisposable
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

    private DbosBuilder NewBuilder() =>
        Dbos.Builder("dbos-facade-sqlite-test")
            .WithOptions(o => o with { Migrate = false })
            .UseSqlite(_fixture.ConnectionString);

    [Fact] public Task RunsRegisteredWorkflowEndToEnd() => DbosTestScenarios.FacadeRunsRegisteredWorkflowEndToEnd(NewBuilder());
    [Fact] public Task RegisterAfterLaunchThrows() => DbosTestScenarios.RegisterAfterLaunchThrows(NewBuilder());
    [Fact] public Task StartBeforeLaunchThrows() => DbosTestScenarios.StartBeforeLaunchThrows(NewBuilder());
    [Fact] public Task LaunchIsIdempotent() => DbosTestScenarios.LaunchIsIdempotent(NewBuilder());
    [Fact] public Task LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped() => DbosTestScenarios.LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherExecutorsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherExecutorsAlone(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherAppVersionsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherAppVersionsAlone(NewBuilder);
}
