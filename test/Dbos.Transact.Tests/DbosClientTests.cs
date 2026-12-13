using Dbos.Transact.Database;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests;

#pragma warning disable CA1812 // proxied/instantiated via reflection
file interface IClientTestStepService
{
    [Step]
    Task<int> AddOneAsync(int value);
}

file sealed class ClientTestStepService : IClientTestStepService
{
    public Task<int> AddOneAsync(int value) => Task.FromResult(value + 1);
}

file interface IClientTestWorkflowService
{
    Task<int> RunAsync(int n);
}

file sealed class ClientTestWorkflowService : IClientTestWorkflowService
{
    private readonly IClientTestStepService _steps;

    public ClientTestWorkflowService(IClientTestStepService steps) => _steps = steps;

    [Workflow]
    public Task<int> RunAsync(int n) => _steps.AddOneAsync(n);
}

// Stops after its first step until the test lets it go: a process that never lets it go plays one that died.
file sealed class ClientTestGate
{
    public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

file sealed class CountingClientTestStepService : IClientTestStepService
{
    public int InvocationCount { get; private set; }

    public Task<int> AddOneAsync(int value)
    {
        InvocationCount++;
        return Task.FromResult(value + 1);
    }
}

file interface IClientTestGatedWorkflowService
{
    Task<int> RunAsync(int n);
}

file sealed class ClientTestGatedWorkflowService : IClientTestGatedWorkflowService
{
    private readonly IClientTestStepService _steps;
    private readonly ClientTestGate _gate;

    public ClientTestGatedWorkflowService(IClientTestStepService steps, ClientTestGate gate)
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

file static class DbosClientScenarios
{
    /// <summary>Runs a workflow via the in-process facade, then uses a client on a fresh
    /// system-database connection to read the same workflow's status and result.</summary>
    public static async Task ClientObservesWorkflowFromSeparateConnection(
        DbosBuilder builder,
        SystemDatabase clientSystemDatabase)
    {
        var stepImpl = new ClientTestStepService();

        await using var dbos = builder
            .WithOptions(o => o with { ExecutorId = "dbos-client-test" })
            .Build();

        var stepProxy = dbos.RegisterProxy<IClientTestStepService>(stepImpl);
        dbos.RegisterProxy<IClientTestWorkflowService>(new ClientTestWorkflowService(stepProxy));

        await dbos.LaunchAsync();

        var handle = await dbos.StartWorkflowAsync<int>(
            workflowName: nameof(ClientTestWorkflowService.RunAsync),
            className: typeof(ClientTestWorkflowService).FullName,
            instanceName: null,
            args: [11]);

        var result = await handle.GetResultAsync();
        Assert.Equal(12, result);

        await using var client = new DbosClient(clientSystemDatabase, ownsSystemDatabase: true);

        var status = await client.GetWorkflowStatusAsync(handle.WorkflowId);
        Assert.NotNull(status);
        Assert.Equal(WorkflowState.Success, status!.Status);

        var clientResult = await client.GetResultAsync<int>(handle.WorkflowId);
        Assert.Equal(12, clientResult);

        var listed = await client.ListWorkflowsAsync(new ListWorkflowsInput(handle.WorkflowId));
        Assert.Single(listed);
        Assert.Equal(handle.WorkflowId, listed[0].WorkflowId);

        var steps = await client.ListWorkflowStepsAsync(handle.WorkflowId);
        Assert.NotEmpty(steps);
    }

    private static (Dbos Dbos, CountingClientTestStepService Steps) BuildGatedProcess(Func<DbosBuilder> newBuilder, ClientTestGate gate)
    {
        var steps = new CountingClientTestStepService();
        var dbos = newBuilder()
            .WithOptions(o => o with { ExecutorId = $"dbos-client-resume-{Guid.NewGuid():N}" })
            .Build();
        var stepProxy = dbos.RegisterProxy<IClientTestStepService>(steps);
        dbos.RegisterProxy<IClientTestGatedWorkflowService>(new ClientTestGatedWorkflowService(stepProxy, gate));
        return (dbos, steps);
    }

    /// <summary>#125: a workflow started directly and cancelled through a client runs again once the client resumes
    /// it, in a process that is already launched (another executor ID, so its launch's recovery has no part).</summary>
    public static async Task ClientResumeRunsADirectlyStartedWorkflow(Func<DbosBuilder> newBuilder, SystemDatabase clientSystemDatabase)
    {
        var stuck = new ClientTestGate(); // never released: the workflow stays inside its first run
        var (dying, _) = BuildGatedProcess(newBuilder, stuck);
        await dying.LaunchAsync();
        var started = await dying.StartWorkflowAsync<int>(
            nameof(ClientTestGatedWorkflowService.RunAsync), typeof(ClientTestGatedWorkflowService).FullName, null, [5]);
        await stuck.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await dying.DisposeAsync();

        var released = new ClientTestGate();
        released.Release.SetResult();
        var (running, steps) = BuildGatedProcess(newBuilder, released);
        await using var __ = running;
        await running.LaunchAsync();
        await using var client = new DbosClient(clientSystemDatabase, ownsSystemDatabase: true);
        await client.CancelWorkflowAsync(started.WorkflowId);
        Assert.Equal(WorkflowState.Cancelled, (await client.GetWorkflowStatusAsync(started.WorkflowId))!.Status);

        var handle = await client.ResumeWorkflowAsync<int>(started.WorkflowId);

        Assert.Equal(7, await handle.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, steps.InvocationCount);
        var status = await client.GetWorkflowStatusAsync(started.WorkflowId);
        Assert.Equal(WorkflowState.Success, status!.Status);
        Assert.Equal(Constants.DbosInternalQueue, status.QueueName);
    }
}

// ── Postgres ──────────────────────────────────────────────────────────────────

[Collection("Postgres")]
public sealed class PostgresDbosClientTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_client_pg_test";
    private readonly PostgresFixture _fixture;

    public PostgresDbosClientTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public Task ClientObservesWorkflow()
    {
        var builder = Dbos.Builder("dbos-client-pg")
            .WithOptions(o => o with { Migrate = false })
            .UsePostgres(_fixture.ConnectionString, Schema);
        var client = new PostgresSystemDatabase(_fixture.ConnectionString, Schema);
        return DbosClientScenarios.ClientObservesWorkflowFromSeparateConnection(builder, client);
    }

    [Fact]
    public Task ClientResumeRunsADirectlyStartedWorkflow() => DbosClientScenarios.ClientResumeRunsADirectlyStartedWorkflow(
        () => Dbos.Builder("dbos-client-pg").WithOptions(o => o with { Migrate = false }).UsePostgres(_fixture.ConnectionString, Schema),
        new PostgresSystemDatabase(_fixture.ConnectionString, Schema));
}

// ── SQLite ────────────────────────────────────────────────────────────────────

public sealed class SqliteDbosClientTests : IAsyncLifetime, IDisposable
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

    [Fact]
    public Task ClientObservesWorkflow()
    {
        var builder = Dbos.Builder("dbos-client-sqlite")
            .WithOptions(o => o with { Migrate = false })
            .UseSqlite(_fixture.ConnectionString);
        var client = new SqliteSystemDatabase(_fixture.ConnectionString);
        return DbosClientScenarios.ClientObservesWorkflowFromSeparateConnection(builder, client);
    }

    [Fact]
    public Task ClientResumeRunsADirectlyStartedWorkflow() => DbosClientScenarios.ClientResumeRunsADirectlyStartedWorkflow(
        () => Dbos.Builder("dbos-client-sqlite").WithOptions(o => o with { Migrate = false }).UseSqlite(_fixture.ConnectionString),
        new SqliteSystemDatabase(_fixture.ConnectionString));
}
