using System.Reflection;
using Dbos.Transact.Database;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Execution;
using Dbos.Transact.Internal;
using Dbos.Transact.Json;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Sqlite.Database;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Execution;

// ── Shared workflow types ─────────────────────────────────────────────────────

file interface IQueueStepService
{
    [Step]
    Task<int> AddOneAsync(int value);
}

// Counted atomically: a queue service runs the steps of several workflows at once.
file sealed class QueueTrackingStepService : IQueueStepService
{
    private int _invocations;

    public int InvocationCount => Volatile.Read(ref _invocations);

    public Task<int> AddOneAsync(int value)
    {
        Interlocked.Increment(ref _invocations);
        return Task.FromResult(value + 1);
    }
}

file sealed class QueueWorkflowHost
{
    public IQueueStepService Steps { get; }

    public QueueWorkflowHost(IQueueStepService steps) => Steps = steps;

    [Workflow]
    public Task<int> RunAsync(int n) => Steps.AddOneAsync(n);
}

file static class QueueWorkflowHostHelper
{
    private static readonly MethodInfo RunMethod =
        typeof(QueueWorkflowHost).GetMethod(nameof(QueueWorkflowHost.RunAsync))!;

    public static RegisteredWorkflow BuildWorkflow(IQueueStepService steps)
    {
        var target = new QueueWorkflowHost(steps);
        return new RegisteredWorkflow(
            WorkflowName: "RunAsync",
            ClassName: nameof(QueueWorkflowHost),
            InstanceName: null,
            Target: target,
            WorkflowMethod: RunMethod,
            MaxRecoveryAttempts: 3,
            SerializationStrategy: SerializationStrategy.Default);
    }
}

// Rows left PENDING by a process that stopped, written the way another process (or runtime) recorded them.
file static class AbandonedRows
{
    public static async Task<string> SeedAsync(
        SystemDatabase db, string executorId, string appVersion, string workflowName, string? inputs, string serialization)
    {
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            new WorkflowStatusInternal(
                WorkflowId: id, WorkflowName: workflowName, ClassName: nameof(QueueWorkflowHost), InstanceName: null,
                QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
                AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: inputs,
                ExecutorId: executorId, AppVersion: appVersion, AppId: null, Timeout: null, Deadline: null,
                ParentWorkflowId: null, Serialization: serialization),
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return id;
    }

    // An ENQUEUED row on a queue, written the way another process recorded it.
    public static async Task<string> EnqueueAsync(
        SystemDatabase db, string queueName, string appVersion, string workflowName, string? inputs, string serialization)
    {
        var id = Guid.NewGuid().ToString();
        await db.InitWorkflowStatusAsync(
            new WorkflowStatusInternal(
                WorkflowId: id, WorkflowName: workflowName, ClassName: nameof(QueueWorkflowHost), InstanceName: null,
                QueueName: queueName, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
                AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: inputs,
                ExecutorId: "elsewhere", AppVersion: appVersion, AppId: null, Timeout: null, Deadline: null,
                ParentWorkflowId: null, Serialization: serialization),
            maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
        return id;
    }

    // Counts earlier recoveries of a PENDING row. A recovery start never takes a row that holds an owner token, so each
    // round revokes the token first (a cancel, then the fixture's PENDING with none); the recovery start then takes the
    // row and counts one attempt.
    public static async Task AddAttemptsAsync(
        SystemDatabase db, string id, string executorId, string appVersion, int attempts, Func<string, Task> pendingWithNoToken)
    {
        var row = new WorkflowStatusInternal(
            WorkflowId: id, WorkflowName: "RunAsync", ClassName: nameof(QueueWorkflowHost), InstanceName: null,
            QueueName: null, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
            AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null, Inputs: null,
            ExecutorId: executorId, AppVersion: appVersion, AppId: null, Timeout: null, Deadline: null,
            ParentWorkflowId: null, Serialization: DbosJsonSerializer.Instance.Name);
        for (var i = 0; i < attempts; i++)
        {
            await db.CancelWorkflowsAsync([id]);
            await pendingWithNoToken(id);
            var start = await db.InitWorkflowStatusAsync(row, maxRetries: 100, isRecoveryRequest: true, isDequeuedRequest: false);
            Assert.True(start.ShouldExecuteOnThisExecutor);
        }
    }

    public static async Task<WorkflowStatus> WaitForStateAsync(SystemDatabase db, string id, WorkflowState state)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            var status = (await db.GetWorkflowStatusAsync(id, cts.Token))!;
            if (status.Status == state)
                return status;
            await Task.Delay(TimeSpan.FromMilliseconds(20), cts.Token);
        }
    }
}

// ── Shared test logic ─────────────────────────────────────────────────────────

file static class QueueServiceTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static string Unique(string what) => $"{what}-{Guid.NewGuid():N}";

    // Recovered workflows run through the internal queue, which a queue service always polls, whatever it listens to.
    // A row whose data cannot be read in a serialization this executor knows fails alone with its cause recorded; a row
    // of a workflow not registered here, or recorded in a serialization this executor does not know, is not claimed
    // and waits, ENQUEUED and untouched, for an executor that can run it; the rows around them run. Rows recorded with
    // the portable serializer, in this port's array form or in the positionalArgs envelope of the other runtimes, are
    // decoded with that serializer and converted to the declared parameter types.
    public static async Task RecoveredRowsWithBadDataFailAloneRowsItCannotRunWaitAndTheSiblingsRun(SystemDatabase db)
    {
        var deadExecutor = Unique("dead");
        var version = Unique("v");
        var svc = new QueueTrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: deadExecutor, appVersion: version);
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        executor.RegisterWorkflow(QueueWorkflowHostHelper.BuildWorkflow(proxy));

        var unregistered = await AbandonedRows.SeedAsync(db, deadExecutor, version, "NotRegisteredHere",
            DbosJsonSerializer.Instance.Serialize(new object?[] { 1 }), DbosJsonSerializer.Instance.Name);
        var undecodable = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            "not json", DbosJsonSerializer.Instance.Name);
        var typeless = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            "{}", DbosJsonSerializer.Instance.Name); // a csharp_stj value with no type name
        var unknownSerializer = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            "[1]", "some_other_format");
        var portableArray = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            DbosPortableSerializer.Instance.Serialize(new object?[] { 5 }), DbosPortableSerializer.SerializerName);
        var portableEnvelope = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            DbosPortableSerializer.SerializeArgs([7], namedArgs: null), DbosPortableSerializer.SerializerName);
        var namedArgs = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            DbosPortableSerializer.SerializeArgs([3], new Dictionary<string, object?> { ["extra"] = 4 }),
            DbosPortableSerializer.SerializerName);
        var healthy = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync",
            DbosJsonSerializer.Instance.Serialize(new object?[] { 1 }), DbosJsonSerializer.Instance.Name);

        var recovered = await executor.RecoverPendingWorkflowsAsync([deadExecutor], version, CancellationToken.None);
        Assert.Equal(8, recovered.Count);

        await using var queueService = new QueueService(executor, db);
        queueService.SetSpeedupForTest();
        queueService.Start([new Queue(Constants.DbosInternalQueue)], new HashSet<string> { "another-queue" });

        Assert.Equal(6, await db.AwaitWorkflowResultAsync<int>(portableArray, DbosJsonSerializer.Instance).WaitAsync(Patience));
        Assert.Equal(8, await db.AwaitWorkflowResultAsync<int>(portableEnvelope, DbosJsonSerializer.Instance).WaitAsync(Patience));
        Assert.Equal(2, await db.AwaitWorkflowResultAsync<int>(healthy, DbosJsonSerializer.Instance).WaitAsync(Patience));

        var notDecoded = await AbandonedRows.WaitForStateAsync(db, undecodable, WorkflowState.Error);
        Assert.Contains(nameof(DbosWorkflowInputsException), notDecoded.Error!.SerializedError);
        var noType = await AbandonedRows.WaitForStateAsync(db, typeless, WorkflowState.Error);
        Assert.Contains(nameof(DbosWorkflowInputsException), noType.Error!.SerializedError);
        Assert.Contains(nameof(ArgumentNullException), noType.Error.SerializedError); // its cause
        var named = await AbandonedRows.WaitForStateAsync(db, namedArgs, WorkflowState.Error);
        Assert.Contains("named arguments", named.Error!.SerializedError);
        Assert.Equal(3, svc.InvocationCount);

        // Every other row is settled by now, and the poller has passed over these many times.
        foreach (var id in new[] { unregistered, unknownSerializer })
        {
            var waiting = (await db.GetWorkflowStatusAsync(id))!;
            Assert.Equal(WorkflowState.Enqueued, waiting.Status);
            Assert.Equal(Constants.DbosInternalQueue, waiting.QueueName);
            Assert.Equal(1, waiting.RecoveryAttempts); // never claimed
            Assert.Null(waiting.Error);
        }
    }

    // On a queue of concurrency one, a row of a workflow this executor has not registered is not claimed: it takes no
    // slot, stays ENQUEUED for an executor that has it, and the registered sibling behind it runs.
    public static async Task AnUnregisteredRowTakesNoSlotOfAConcurrencyOneQueue(SystemDatabase db)
    {
        var version = Unique("v");
        var svc = new QueueTrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: Unique("exec"), appVersion: version);
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);
        executor.RegisterWorkflow(rw);
        var queue = new Queue(Unique("one-q"), Concurrency: 1, WorkerConcurrency: null,
            PriorityEnabled: false, PartitioningEnabled: false, RateLimit: null);

        var other = await AbandonedRows.EnqueueAsync(db, queue.Name, version, "NotRegisteredHere",
            DbosJsonSerializer.Instance.Serialize(new object?[] { 1 }), DbosJsonSerializer.Instance.Name);
        await Task.Delay(TimeSpan.FromMilliseconds(20)); // the sibling is younger: first in line is the row it cannot run
        var handle = await executor.StartWorkflowAsync<int>(rw, args: [5], options: new StartWorkflowOptions { QueueName = queue.Name });

        await using var queueService = new QueueService(executor, db);
        queueService.SetSpeedupForTest();
        queueService.Start([queue], new HashSet<string>());

        Assert.Equal(6, await handle.GetResultAsync().WaitAsync(Patience));
        var waiting = (await db.GetWorkflowStatusAsync(other))!;
        Assert.Equal(WorkflowState.Enqueued, waiting.Status);
        Assert.Equal(0, waiting.RecoveryAttempts);
    }

    // The dead-letter cutoff is attempts > MaxRecoveryAttempts + 1. A workflow past it is dead-lettered on its queue;
    // its sibling at the cutoff runs.
    public static async Task AnExhaustedWorkflowIsDeadLetteredOnItsQueueAndItsSiblingAtTheCutoffRuns(SystemDatabase db, Func<string, Task> pendingWithNoToken)
    {
        var deadExecutor = Unique("dead");
        var version = Unique("v");
        var svc = new QueueTrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: deadExecutor, appVersion: version);
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var workflow = QueueWorkflowHostHelper.BuildWorkflow(proxy); // MaxRecoveryAttempts: 3, so the cutoff is 4
        executor.RegisterWorkflow(workflow);
        var inputs = DbosJsonSerializer.Instance.Serialize(new object?[] { 1 });

        var exhausted = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync", inputs, DbosJsonSerializer.Instance.Name);
        var atCutoff = await AbandonedRows.SeedAsync(db, deadExecutor, version, "RunAsync", inputs, DbosJsonSerializer.Instance.Name);
        // Seeded with 1 attempt each. The queue's claim adds one: 4 + 1 = 5 > 4 for one, 3 + 1 = 4 for the other.
        await AbandonedRows.AddAttemptsAsync(db, exhausted, deadExecutor, version, 3, pendingWithNoToken);
        await AbandonedRows.AddAttemptsAsync(db, atCutoff, deadExecutor, version, 2, pendingWithNoToken);

        await executor.RecoverPendingWorkflowsAsync([deadExecutor], version, CancellationToken.None);
        await using var queueService = new QueueService(executor, db);
        queueService.SetSpeedupForTest();
        queueService.Start([new Queue(Constants.DbosInternalQueue)], new HashSet<string>());

        Assert.Equal(2, await db.AwaitWorkflowResultAsync<int>(atCutoff, DbosJsonSerializer.Instance).WaitAsync(Patience));
        Assert.Equal(4, (await db.GetWorkflowStatusAsync(atCutoff))!.RecoveryAttempts);

        var deadLettered = await AbandonedRows.WaitForStateAsync(db, exhausted, WorkflowState.MaxRecoveryAttemptsExceeded);
        Assert.Equal(5, deadLettered.RecoveryAttempts);
        Assert.Equal(Constants.DbosInternalQueue, deadLettered.QueueName); // kept, as Java's dead letter does
        Assert.Equal(1, svc.InvocationCount); // only the sibling ran
    }

    // A queue service claims the workflows of its executor's application version (as Java's QueueService), not only
    // those recorded with none.
    public static async Task AQueueServiceRunsWorkflowsOfItsApplicationVersion(SystemDatabase db)
    {
        var svc = new QueueTrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, executorId: Unique("exec"), appVersion: Unique("v"));
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);
        executor.RegisterWorkflow(rw);

        await using var queueService = new QueueService(executor, db);
        queueService.SetSpeedupForTest();
        var queue = new Queue(Unique("versioned-q"));
        queueService.Start([queue], new HashSet<string>());

        var handle = await executor.StartWorkflowAsync<int>(rw, args: [5], options: new StartWorkflowOptions { QueueName = queue.Name });
        Assert.Equal(6, await handle.GetResultAsync().WaitAsync(Patience));
    }
    public static async Task EnqueueDequeue_WorkflowCompletesViaQueue(SystemDatabase db)
    {
        var svc = new QueueTrackingStepService();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, "test-exec");
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);
        executor.RegisterWorkflow(rw);

        await using var queueService = new QueueService(executor, db);
        queueService.SetSpeedupForTest();
        var queue = new Queue("enqueue-dequeue-q");
        queueService.Start([queue], new HashSet<string>());

        var opts = new StartWorkflowOptions { QueueName = queue.Name };
        var handle = await executor.StartWorkflowAsync<int>(rw, args: [5], options: opts);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await handle.GetResultAsync(cts.Token);

        Assert.Equal(6, result);
        Assert.Equal(1, svc.InvocationCount);
    }

    public static async Task GlobalConcurrencyLimit_LimitsDequeue(SystemDatabase db)
    {
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, "test-exec");
        var svc = new QueueTrackingStepService();
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);

        var queue = new Queue("concurrency-q", Concurrency: 2, WorkerConcurrency: null,
            PriorityEnabled: false, PartitioningEnabled: false, RateLimit: null);

        // Enqueue 3 workflows — each goes to ENQUEUED state, not executed yet
        for (int i = 0; i < 3; i++)
            await executor.StartWorkflowAsync<int>(rw, args: [i],
                options: new StartWorkflowOptions { QueueName = queue.Name });

        // First dequeue: 0 PENDING, global limit=2 → dequeues 2
        var dequeued1 = await db.GetAndStartQueuedWorkflowsAsync(queue, "exec-a", null, null, Guid.NewGuid().ToString());
        Assert.Equal(2, dequeued1.Count);

        // Second dequeue: 2 PENDING (global limit=2), available=0 → empty
        var dequeued2 = await db.GetAndStartQueuedWorkflowsAsync(queue, "exec-b", null, null, Guid.NewGuid().ToString());
        Assert.Empty(dequeued2);
    }

    public static async Task WorkerConcurrencyLimit_LimitsPerExecutorDequeue(SystemDatabase db)
    {
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, "test-exec");
        var svc = new QueueTrackingStepService();
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);

        var queue = new Queue("worker-concurrency-q", Concurrency: null, WorkerConcurrency: 1,
            PriorityEnabled: false, PartitioningEnabled: false, RateLimit: null);

        // Enqueue 3 workflows
        for (int i = 0; i < 3; i++)
            await executor.StartWorkflowAsync<int>(rw, args: [i],
                options: new StartWorkflowOptions { QueueName = queue.Name });

        // exec-a dequeues 1 (workerConcurrency=1, localPending=0 → maxTasks=1)
        var dequeued1 = await db.GetAndStartQueuedWorkflowsAsync(queue, "exec-a", null, null, Guid.NewGuid().ToString());
        Assert.Single(dequeued1);

        // exec-a tries again: 1 PENDING for exec-a, maxTasks = max(0, 1-1) = 0 → empty
        var dequeued2 = await db.GetAndStartQueuedWorkflowsAsync(queue, "exec-a", null, null, Guid.NewGuid().ToString());
        Assert.Empty(dequeued2);

        // exec-b has 0 PENDING, maxTasks = 1 → dequeues 1
        var dequeued3 = await db.GetAndStartQueuedWorkflowsAsync(queue, "exec-b", null, null, Guid.NewGuid().ToString());
        Assert.Single(dequeued3);
    }
}

// ── Postgres ──────────────────────────────────────────────────────────────────

[Collection("Postgres")]
public sealed class PostgresQueueServiceTests : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Schema = "dbos_queue_pg_test";
    private readonly PostgresFixture _fixture;

    public PostgresQueueServiceTests(PostgresFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, Schema);
        await mgr.RunAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private PostgresSystemDatabase OpenDb() => new(_fixture.ConnectionString, Schema);

    [Fact]
    public async Task EnqueueDequeue_WorkflowCompletesViaQueue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.EnqueueDequeue_WorkflowCompletesViaQueue(db);
    }

    [Fact]
    public async Task GlobalConcurrencyLimit_LimitsDequeue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.GlobalConcurrencyLimit_LimitsDequeue(db);
    }

    [Fact]
    public async Task WorkerConcurrencyLimit_LimitsPerExecutorDequeue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.WorkerConcurrencyLimit_LimitsPerExecutorDequeue(db);
    }

    [Fact]
    public async Task RecoveredRowsWithBadDataFailAloneRowsItCannotRunWaitAndTheSiblingsRun()
    {
        await using var db = OpenDb();
        await QueueServiceTests.RecoveredRowsWithBadDataFailAloneRowsItCannotRunWaitAndTheSiblingsRun(db);
    }

    [Fact]
    public async Task AnUnregisteredRowTakesNoSlotOfAConcurrencyOneQueue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AnUnregisteredRowTakesNoSlotOfAConcurrencyOneQueue(db);
    }

    [Fact]
    public async Task AnExhaustedWorkflowIsDeadLetteredOnItsQueueAndItsSiblingAtTheCutoffRuns()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AnExhaustedWorkflowIsDeadLetteredOnItsQueueAndItsSiblingAtTheCutoffRuns(
            db, id => PendingWithNoToken.OnPostgresAsync(_fixture.ConnectionString, Schema, id));
    }

    [Fact]
    public async Task AQueueServiceRunsWorkflowsOfItsApplicationVersion()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AQueueServiceRunsWorkflowsOfItsApplicationVersion(db);
    }

    /// <summary>PG-only: two workers racing for the same queue claim distinct items via SKIP LOCKED.</summary>
    [Fact]
    public async Task SkipLocked_MultipleWorkers_ClaimDistinctItems()
    {
        await using var db = OpenDb();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, "test-exec");
        var svc = new QueueTrackingStepService();
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);

        var queue = new Queue("skip-locked-q"); // no global concurrency → uses SKIP LOCKED

        // Enqueue 4 workflows
        for (int i = 0; i < 4; i++)
            await executor.StartWorkflowAsync<int>(rw, args: [i],
                options: new StartWorkflowOptions { QueueName = queue.Name });

        // Two executors dequeue concurrently — each should claim distinct items
        var task1 = db.GetAndStartQueuedWorkflowsAsync(queue, "worker-1", null, null, Guid.NewGuid().ToString());
        var task2 = db.GetAndStartQueuedWorkflowsAsync(queue, "worker-2", null, null, Guid.NewGuid().ToString());
        var (dequeued1, dequeued2) = (await task1, await task2);

        var allIds = dequeued1.Concat(dequeued2).ToList();
        Assert.Equal(4, allIds.Count);
        Assert.Equal(4, allIds.Distinct().Count()); // no duplicates
    }
}

// ── SQLite ────────────────────────────────────────────────────────────────────

public sealed class SqliteQueueServiceTests : IAsyncLifetime, IDisposable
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
    public async Task EnqueueDequeue_WorkflowCompletesViaQueue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.EnqueueDequeue_WorkflowCompletesViaQueue(db);
    }

    [Fact]
    public async Task GlobalConcurrencyLimit_LimitsDequeue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.GlobalConcurrencyLimit_LimitsDequeue(db);
    }

    [Fact]
    public async Task WorkerConcurrencyLimit_LimitsPerExecutorDequeue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.WorkerConcurrencyLimit_LimitsPerExecutorDequeue(db);
    }

    [Fact]
    public async Task RecoveredRowsWithBadDataFailAloneRowsItCannotRunWaitAndTheSiblingsRun()
    {
        await using var db = OpenDb();
        await QueueServiceTests.RecoveredRowsWithBadDataFailAloneRowsItCannotRunWaitAndTheSiblingsRun(db);
    }

    [Fact]
    public async Task AnUnregisteredRowTakesNoSlotOfAConcurrencyOneQueue()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AnUnregisteredRowTakesNoSlotOfAConcurrencyOneQueue(db);
    }

    [Fact]
    public async Task AnExhaustedWorkflowIsDeadLetteredOnItsQueueAndItsSiblingAtTheCutoffRuns()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AnExhaustedWorkflowIsDeadLetteredOnItsQueueAndItsSiblingAtTheCutoffRuns(
            db, id => PendingWithNoToken.OnSqliteAsync(_fixture.ConnectionString, id));
    }

    [Fact]
    public async Task AQueueServiceRunsWorkflowsOfItsApplicationVersion()
    {
        await using var db = OpenDb();
        await QueueServiceTests.AQueueServiceRunsWorkflowsOfItsApplicationVersion(db);
    }

    /// <summary>SQLite-only: BEGIN IMMEDIATE serializes concurrent dequeue — no double-claim.</summary>
    [Fact]
    public async Task BeginImmediate_ConcurrentDequeue_NoDoubleClaim()
    {
        await using var db = OpenDb();
        var executor = new DbosExecutor(db, DbosJsonSerializer.Instance, "test-exec");
        var svc = new QueueTrackingStepService();
        var proxy = DbosProxyFactory.CreateProxy<IQueueStepService>(svc, null, executor.CreateInvocationHandler());
        var rw = QueueWorkflowHostHelper.BuildWorkflow(proxy);

        var queue = new Queue("no-double-claim-q");

        // Enqueue 1 workflow
        await executor.StartWorkflowAsync<int>(rw, args: [7],
            options: new StartWorkflowOptions { QueueName = queue.Name });

        // Two concurrent dequeue attempts — only one should claim the single item
        await using var db2 = OpenDb();
        var task1 = db.GetAndStartQueuedWorkflowsAsync(queue, "worker-1", null, null, Guid.NewGuid().ToString());
        var task2 = db2.GetAndStartQueuedWorkflowsAsync(queue, "worker-2", null, null, Guid.NewGuid().ToString());
        var (ids1, ids2) = (await task1, await task2);

        var total = ids1.Count + ids2.Count;
        Assert.Equal(1, total); // exactly one worker claimed the item
    }
}
