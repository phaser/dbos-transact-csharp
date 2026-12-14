using System.Net;
using System.Net.Sockets;
using Dbos.Transact.Database;
using Dbos.Transact.Execution;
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

    // Runs in the workflow body once it is let go, before its second step.
    public Func<Task>? AfterRelease { get; set; }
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
        if (_gate.AfterRelease is { } afterRelease)
            await afterRelease();
        return await _steps.AddOneAsync(first);
    }
}
// Counts what it is told; throws at its first launch when asked to.
file sealed class CountingLifecycleListener(bool throwAtFirstLaunch) : IDbosLifecycleListener
{
    public const string LaunchFailure = "this listener refuses its first launch";

    public int Launched { get; private set; }
    public int ShutDown { get; private set; }

    public void DbosLaunched()
    {
        Launched++;
        if (throwAtFirstLaunch && Launched == 1)
            throw new InvalidOperationException(LaunchFailure);
    }

    public void DbosShutDown() => ShutDown++;
}

// Fails its first launch, after it gave any worker that admits a workflow body time to admit one: it records whether a
// body passed the gate's first step meanwhile.
file sealed class WatchfulFailingListener(RestartGate gate) : IDbosLifecycleListener
{
    public static readonly TimeSpan Watch = TimeSpan.FromSeconds(3);

    public int Launched { get; private set; }
    public bool BodyEnteredBeforeTheFailure { get; private set; }

    public void DbosLaunched()
    {
        Launched++;
        if (Launched > 1)
            return;
        BodyEnteredBeforeTheFailure = gate.Reached.Task.Wait(Watch);
        throw new InvalidOperationException(CountingLifecycleListener.LaunchFailure);
    }

    public void DbosShutDown() { }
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
        var (dbos, steps) = BuildRestartProcess(builder, executorId, gate, appVersion);
        await dbos.LaunchAsync();
        return (dbos, steps);
    }

    private static (Dbos Dbos, DbosTestStepService Steps) BuildRestartProcess(
        DbosBuilder builder, string executorId, RestartGate gate, string? appVersion = null,
        Func<DbosOptions, DbosOptions>? options = null, string? queueName = null)
    {
        var steps = new DbosTestStepService();
        var dbos = builder
            .WithOptions(o => (options ?? (x => x))(o with { ExecutorId = executorId, AppVersion = appVersion }))
            .Build();
        var stepProxy = dbos.RegisterProxy<IDbosTestStepService>(steps);
        dbos.RegisterProxy<IDbosRestartWorkflowService>(new DbosRestartWorkflowService(stepProxy, gate));
        if (queueName is not null)
            dbos.RegisterQueue(new Queue(queueName));
        return (dbos, steps);
    }

    // With a queue name, the workflow is started on that queue and the dying process serves the queue.
    private static async Task<string> StartAndKillAsync(
        DbosBuilder builder, string executorId, string? appVersion = null, string? queueName = null)
    {
        var gate = new RestartGate(); // never released: the workflow stays inside its first run
        var (dying, dyingSteps) = BuildRestartProcess(builder, executorId, gate, appVersion, queueName: queueName);
        await dying.LaunchAsync();
        var handle = await dying.StartWorkflowAsync<int>(
            nameof(DbosRestartWorkflowService.RunAsync), typeof(DbosRestartWorkflowService).FullName, null, [5],
            queueName is null ? null : new StartWorkflowOptions { QueueName = queueName });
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
        // It ran through the internal queue, and its one recovered start counted one attempt.
        Assert.Equal(Constants.DbosInternalQueue, status.QueueName);
        Assert.Equal(2, status.RecoveryAttempts);
    }

    // A launch returns workflows to their queues and runs no body itself: a recovered workflow runs once the runtime is
    // usable, so its body can call this instance.
    public static async Task ARecoveredWorkflowRunsAfterLaunchAndCanUseTheRuntime(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId);

        var released = new RestartGate();
        released.Release.SetResult();
        var (restarted, _) = BuildRestartProcess(newBuilder(), executorId, released);
        await using var __ = restarted;
        WorkflowState? seenFromTheBody = null;
        released.AfterRelease = async () => seenFromTheBody = (await restarted.GetWorkflowStatusAsync(workflowId))!.Status;

        await restarted.LaunchAsync();

        Assert.Equal(7, await restarted.GetResultAsync<int>(workflowId).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(WorkflowState.Pending, seenFromTheBody);
    }

    // A launch that fails after it opened the database stops what it started: nothing runs the recovered workflow, and
    // the same instance can launch again and finish it.
    public static async Task ALaunchThatFailsStopsWhatItStartedAndCanBeRetried(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId);

        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var released = new RestartGate();
        released.Release.SetResult();
        var (restarted, steps) = BuildRestartProcess(newBuilder(), executorId, released,
            options: o => o with { AdminServer = true, AdminServerPort = port });
        await using var _ = restarted;

        await Assert.ThrowsAnyAsync<Exception>(() => restarted.LaunchAsync());
        Assert.False(restarted.IsLaunched);
        await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.GetWorkflowStatusAsync(workflowId));

        occupied.Stop();
        await restarted.LaunchAsync();
        Assert.Equal(7, await restarted.GetResultAsync<int>(workflowId).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, steps.InvocationCount);
    }

    // #125: a cancelled workflow runs again once it is resumed, in a process that is already launched. A process with
    // another executor ID resumes it, so the launch's recovery has no part in the run. The workflow is started
    // directly (queue: null) or on a queue (startQueue); the resume names a queue or none (resumeQueue).
    private static async Task AResumedWorkflowRunsWithoutARelaunch(
        Func<DbosBuilder> newBuilder, string? startQueue, string? resumeQueue, string expectedQueue)
    {
        var workflowId = await StartAndKillAsync(newBuilder(), NewExecutorId(), queueName: startQueue);

        var released = new RestartGate();
        released.Release.SetResult();
        var servedQueue = expectedQueue == Constants.DbosInternalQueue ? null : expectedQueue;
        var (running, steps) = BuildRestartProcess(newBuilder(), NewExecutorId(), released, queueName: servedQueue);
        await using var _ = running;
        await running.LaunchAsync();
        await running.CancelWorkflowAsync(workflowId);
        Assert.Equal(WorkflowState.Cancelled, (await running.GetWorkflowStatusAsync(workflowId))!.Status);

        var handle = await running.ResumeWorkflowAsync<int>(workflowId, resumeQueue);

        Assert.Equal(7, await handle.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        // The first step was recorded before the cancel. Only the second one runs here.
        Assert.Equal(1, steps.InvocationCount);
        var status = await running.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Success, status!.Status);
        Assert.Equal(expectedQueue, status.QueueName);
    }

    public static Task AResumeRunsADirectlyStartedWorkflowOnTheInternalQueue(Func<DbosBuilder> newBuilder) =>
        AResumedWorkflowRunsWithoutARelaunch(newBuilder, startQueue: null, resumeQueue: null, Constants.DbosInternalQueue);

    public static Task AResumeRunsADirectlyStartedWorkflowOnTheQueueItNames(Func<DbosBuilder> newBuilder) =>
        AResumedWorkflowRunsWithoutARelaunch(newBuilder, startQueue: null, resumeQueue: "resume-named-queue", "resume-named-queue");

    public static Task AResumeReturnsAQueuedWorkflowToItsOwnQueue(Func<DbosBuilder> newBuilder) =>
        AResumedWorkflowRunsWithoutARelaunch(newBuilder, startQueue: "resume-own-queue", resumeQueue: null, "resume-own-queue");

    public static Task AResumeMovesAQueuedWorkflowToTheQueueItNames(Func<DbosBuilder> newBuilder) =>
        AResumedWorkflowRunsWithoutARelaunch(newBuilder, startQueue: "resume-left-queue", resumeQueue: "resume-moved-queue", "resume-moved-queue");

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static bool Listens(int port)
    {
        using var client = new TcpClient();
        try
        {
            client.Connect(IPAddress.Loopback, port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // A lifecycle listener that throws fails the launch like any other part of it: the listeners told of the launch are
    // told of its end, what started is stopped, the instance is not launched, and the launch can be retried.
    public static async Task ALaunchWhoseListenerThrowsStopsWhatItStartedAndCanBeRetried(Func<DbosBuilder> newBuilder)
    {
        var port = FreePort();
        var steps = new DbosTestStepService();
        await using var dbos = newBuilder()
            .WithOptions(o => o with { ExecutorId = NewExecutorId(), AdminServer = true, AdminServerPort = port })
            .Build();
        var stepProxy = dbos.RegisterProxy<IDbosTestStepService>(steps);
        dbos.RegisterProxy<IDbosTestWorkflowService>(new DbosTestWorkflowService(stepProxy));
        var calm = new CountingLifecycleListener(throwAtFirstLaunch: false);
        var failing = new CountingLifecycleListener(throwAtFirstLaunch: true);
        dbos.RegisterLifecycleListener(calm);
        dbos.RegisterLifecycleListener(failing);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dbos.LaunchAsync());
        Assert.Equal(CountingLifecycleListener.LaunchFailure, error.Message);
        Assert.False(dbos.IsLaunched);
        Assert.False(Listens(port)); // the admin server, started before the listeners, was stopped
        await Assert.ThrowsAsync<InvalidOperationException>(() => dbos.GetWorkflowStatusAsync("any"));
        // The listeners are told in no set order: one told of the launch before the failure is told of its end.
        Assert.Equal(calm.Launched, calm.ShutDown);
        Assert.Equal((1, 0), (failing.Launched, failing.ShutDown));

        await dbos.LaunchAsync();
        Assert.True(dbos.IsLaunched);
        Assert.Equal(2, failing.Launched);
        Assert.Equal(calm.ShutDown + 1, calm.Launched);
        var handle = await dbos.StartWorkflowAsync<int>(
            nameof(DbosTestWorkflowService.RunAsync), typeof(DbosTestWorkflowService).FullName, null, [5]);
        Assert.Equal(6, await handle.GetResultAsync().WaitAsync(TimeSpan.FromSeconds(30)));
    }

    // The workers (queue and scheduler services) are the first part of a launch that may run a workflow body. When they
    // start, the instance is launched, so a body may call it, the admin server listens, and the lifecycle listeners
    // have been told.
    public static async Task WhenTheWorkersStartTheInstanceIsLaunchedAndTheAdminServerListens(Func<DbosBuilder> newBuilder)
    {
        var port = FreePort();
        await using var dbos = newBuilder()
            .WithOptions(o => o with { ExecutorId = NewExecutorId(), AdminServer = true, AdminServerPort = port })
            .Build();
        var listener = new CountingLifecycleListener(throwAtFirstLaunch: false);
        dbos.RegisterLifecycleListener(listener);
        bool? launched = null;
        bool? listening = null;
        int? listenersTold = null;
        dbos.BeforeWorkersStart = () =>
        {
            launched = dbos.IsLaunched;
            listening = Listens(port);
            listenersTold = listener.Launched;
        };

        await dbos.LaunchAsync();

        Assert.True(launched);
        Assert.True(listening);
        Assert.Equal(1, listenersTold);
    }

    // The lifecycle listeners run before any worker admits a workflow body. A listener that throws fails the launch
    // with no body admitted: the recovered workflow stays ENQUEUED with its attempts, and the retried launch runs it.
    public static async Task AListenerThatThrowsFailsTheLaunchBeforeAnyBodyIsAdmitted(
        Func<DbosBuilder> newBuilder, Func<SystemDatabase> observer)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId);

        var gate = new RestartGate();
        gate.Release.SetResult();
        var (restarted, steps) = BuildRestartProcess(newBuilder(), executorId, gate);
        await using var _ = restarted;
        var listener = new WatchfulFailingListener(gate);
        restarted.RegisterLifecycleListener(listener);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => restarted.LaunchAsync());
        Assert.Equal(CountingLifecycleListener.LaunchFailure, error.Message);
        Assert.False(listener.BodyEnteredBeforeTheFailure);
        Assert.False(gate.Reached.Task.IsCompleted);
        Assert.Equal(0, steps.InvocationCount);
        // The launch's recovery returned the workflow to its queue; no claim took it.
        await using (var db = observer())
        {
            var waiting = await db.GetWorkflowStatusAsync(workflowId);
            Assert.Equal(WorkflowState.Enqueued, waiting!.Status);
            Assert.Equal(1, waiting.RecoveryAttempts);
            // Only the first step, recorded by the process that died.
            Assert.Single(await db.ListWorkflowStepsAsync(workflowId, loadOutput: false, limit: null, offset: null));
        }

        await restarted.LaunchAsync();
        Assert.Equal(7, await restarted.GetResultAsync<int>(workflowId).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, steps.InvocationCount); // the second step only
        Assert.Equal(2, listener.Launched);
        var done = await restarted.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Success, done!.Status);
        Assert.Equal(2, done.RecoveryAttempts); // one claim, by the retried launch
    }

    // With a Conductor key, the Conductor decides which executors are gone and requests their recovery. Launch starts
    // no Conductor and leaves the workflow as it is.
    public static async Task LaunchWithAConductorKeyLeavesRecoveryToTheConductor(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId);

        var released = new RestartGate();
        released.Release.SetResult();
        var (restarted, steps) = BuildRestartProcess(newBuilder(), executorId, released,
            options: o => o with { ConductorKey = "conductor-test-key" });
        await using var _ = restarted;
        await restarted.LaunchAsync();

        await AssertUntouchedAsync(restarted, workflowId, executorId);
        Assert.Equal(0, steps.InvocationCount);
    }

    // When launch returns, its recovery is over. A queue only claims ENQUEUED workflows, so a workflow still PENDING
    // then is out of the launch's scope and stays as it is: no wait is needed to see that.
    private static async Task AssertUntouchedAsync(Dbos dbos, string workflowId, string executorId)
    {
        var status = await dbos.GetWorkflowStatusAsync(workflowId);
        Assert.Equal(WorkflowState.Pending, status!.Status);
        Assert.Equal(executorId, status.ExecutorId);
        Assert.Equal(1, status.RecoveryAttempts);
        Assert.Null(status.QueueName);
    }

    public static async Task LaunchLeavesWorkflowsOfOtherAppVersionsAlone(Func<DbosBuilder> newBuilder)
    {
        var executorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), executorId, appVersion: "1.0.0");

        var released = new RestartGate();
        released.Release.SetResult();
        var (upgraded, steps) = await LaunchRestartProcessAsync(newBuilder(), executorId, released, "2.0.0");
        await using var _ = upgraded;

        await AssertUntouchedAsync(upgraded, workflowId, executorId);
        Assert.Equal(0, steps.InvocationCount);
    }

    public static async Task LaunchLeavesWorkflowsOfOtherExecutorsAlone(Func<DbosBuilder> newBuilder)
    {
        var deadExecutorId = NewExecutorId();
        var workflowId = await StartAndKillAsync(newBuilder(), deadExecutorId);

        var released = new RestartGate();
        released.Release.SetResult();
        var (other, steps) = await LaunchRestartProcessAsync(newBuilder(), NewExecutorId(), released);
        await using var _ = other;

        await AssertUntouchedAsync(other, workflowId, deadExecutorId);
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
    [Fact] public Task ARecoveredWorkflowRunsAfterLaunchAndCanUseTheRuntime() => DbosTestScenarios.ARecoveredWorkflowRunsAfterLaunchAndCanUseTheRuntime(NewBuilder);
    [Fact] public Task ALaunchThatFailsStopsWhatItStartedAndCanBeRetried() => DbosTestScenarios.ALaunchThatFailsStopsWhatItStartedAndCanBeRetried(NewBuilder);
    [Fact] public Task LaunchWithAConductorKeyLeavesRecoveryToTheConductor() => DbosTestScenarios.LaunchWithAConductorKeyLeavesRecoveryToTheConductor(NewBuilder);
    [Fact] public Task ALaunchWhoseListenerThrowsStopsWhatItStartedAndCanBeRetried() => DbosTestScenarios.ALaunchWhoseListenerThrowsStopsWhatItStartedAndCanBeRetried(NewBuilder);
    [Fact] public Task WhenTheWorkersStartTheInstanceIsLaunchedAndTheAdminServerListens() => DbosTestScenarios.WhenTheWorkersStartTheInstanceIsLaunchedAndTheAdminServerListens(NewBuilder);
    [Fact] public Task AListenerThatThrowsFailsTheLaunchBeforeAnyBodyIsAdmitted() => DbosTestScenarios.AListenerThatThrowsFailsTheLaunchBeforeAnyBodyIsAdmitted(NewBuilder, () => new PostgresSystemDatabase(_fixture.ConnectionString, Schema));
    [Fact] public Task AResumeRunsADirectlyStartedWorkflowOnTheInternalQueue() => DbosTestScenarios.AResumeRunsADirectlyStartedWorkflowOnTheInternalQueue(NewBuilder);
    [Fact] public Task AResumeRunsADirectlyStartedWorkflowOnTheQueueItNames() => DbosTestScenarios.AResumeRunsADirectlyStartedWorkflowOnTheQueueItNames(NewBuilder);
    [Fact] public Task AResumeReturnsAQueuedWorkflowToItsOwnQueue() => DbosTestScenarios.AResumeReturnsAQueuedWorkflowToItsOwnQueue(NewBuilder);
    [Fact] public Task AResumeMovesAQueuedWorkflowToTheQueueItNames() => DbosTestScenarios.AResumeMovesAQueuedWorkflowToTheQueueItNames(NewBuilder);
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

    // SQLite only: the tracking database is a SQLite one. A launch that fails closes the database it opened.
    [Fact]
    public async Task AFailedLaunchDisposesTheDatabaseItOpened()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var opened = new List<TrackingSqliteSystemDatabase>();
        await using var dbos = Dbos.Builder("dbos-facade-sqlite-test")
            .WithOptions(o => o with { Migrate = false, AdminServer = true, AdminServerPort = port })
            .UseSystemDatabase(serializer =>
            {
                var db = new TrackingSqliteSystemDatabase(_fixture.ConnectionString, serializer);
                opened.Add(db);
                return db;
            })
            .Build();

        await Assert.ThrowsAnyAsync<Exception>(() => dbos.LaunchAsync());

        var database = Assert.Single(opened);
        Assert.True(database.Started);
        Assert.True(database.Disposed);
        Assert.False(dbos.IsLaunched);
    }

    [Fact] public Task RunsRegisteredWorkflowEndToEnd() => DbosTestScenarios.FacadeRunsRegisteredWorkflowEndToEnd(NewBuilder());
    [Fact] public Task RegisterAfterLaunchThrows() => DbosTestScenarios.RegisterAfterLaunchThrows(NewBuilder());
    [Fact] public Task StartBeforeLaunchThrows() => DbosTestScenarios.StartBeforeLaunchThrows(NewBuilder());
    [Fact] public Task LaunchIsIdempotent() => DbosTestScenarios.LaunchIsIdempotent(NewBuilder());
    [Fact] public Task LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped() => DbosTestScenarios.LaunchResumesAWorkflowThatWasRunningWhenTheProcessStopped(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherExecutorsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherExecutorsAlone(NewBuilder);
    [Fact] public Task LaunchLeavesWorkflowsOfOtherAppVersionsAlone() => DbosTestScenarios.LaunchLeavesWorkflowsOfOtherAppVersionsAlone(NewBuilder);
    [Fact] public Task ARecoveredWorkflowRunsAfterLaunchAndCanUseTheRuntime() => DbosTestScenarios.ARecoveredWorkflowRunsAfterLaunchAndCanUseTheRuntime(NewBuilder);
    [Fact] public Task ALaunchThatFailsStopsWhatItStartedAndCanBeRetried() => DbosTestScenarios.ALaunchThatFailsStopsWhatItStartedAndCanBeRetried(NewBuilder);
    [Fact] public Task LaunchWithAConductorKeyLeavesRecoveryToTheConductor() => DbosTestScenarios.LaunchWithAConductorKeyLeavesRecoveryToTheConductor(NewBuilder);
    [Fact] public Task ALaunchWhoseListenerThrowsStopsWhatItStartedAndCanBeRetried() => DbosTestScenarios.ALaunchWhoseListenerThrowsStopsWhatItStartedAndCanBeRetried(NewBuilder);
    [Fact] public Task WhenTheWorkersStartTheInstanceIsLaunchedAndTheAdminServerListens() => DbosTestScenarios.WhenTheWorkersStartTheInstanceIsLaunchedAndTheAdminServerListens(NewBuilder);
    [Fact] public Task AListenerThatThrowsFailsTheLaunchBeforeAnyBodyIsAdmitted() => DbosTestScenarios.AListenerThatThrowsFailsTheLaunchBeforeAnyBodyIsAdmitted(NewBuilder, () => new SqliteSystemDatabase(_fixture.ConnectionString));
    [Fact] public Task AResumeRunsADirectlyStartedWorkflowOnTheInternalQueue() => DbosTestScenarios.AResumeRunsADirectlyStartedWorkflowOnTheInternalQueue(NewBuilder);
    [Fact] public Task AResumeRunsADirectlyStartedWorkflowOnTheQueueItNames() => DbosTestScenarios.AResumeRunsADirectlyStartedWorkflowOnTheQueueItNames(NewBuilder);
    [Fact] public Task AResumeReturnsAQueuedWorkflowToItsOwnQueue() => DbosTestScenarios.AResumeReturnsAQueuedWorkflowToItsOwnQueue(NewBuilder);
    [Fact] public Task AResumeMovesAQueuedWorkflowToTheQueueItNames() => DbosTestScenarios.AResumeMovesAQueuedWorkflowToTheQueueItNames(NewBuilder);
}
