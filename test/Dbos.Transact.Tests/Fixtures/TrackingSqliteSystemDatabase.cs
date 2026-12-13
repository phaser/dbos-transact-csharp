using System.Data.Common;
using Dbos.Transact.Database;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Json;
using Dbos.Transact.Sqlite.Database.Daos;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// A SQLite system database, built as <c>SqliteSystemDatabase</c> (which is sealed), that records whether it was
/// started and disposed: for tests of what a launch opens and closes. Given a <see cref="StatementLog" />, its
/// connections (the DAOs' and its own) are <see cref="CountingSqliteConnection" />s that log every statement: for the
/// tests that count statements (DC-13).
/// </summary>
public sealed class TrackingSqliteSystemDatabase : SystemDatabase
{
    private readonly string _connectionString;

    protected override WorkflowDao WorkflowDao { get; }
    protected override StepsDao StepsDao { get; }
    protected override QueuesDao QueuesDao { get; }
    protected override NotificationsDao NotificationsDao { get; }
    protected override SchedulesDao SchedulesDao { get; }
    protected override StreamsDao StreamsDao { get; }
    protected override EventDispatchKvDao EventDispatchKvDao { get; }

    public bool Started { get; private set; }
    public bool Disposed { get; private set; }

    private readonly StatementLog? _log;

    public TrackingSqliteSystemDatabase(string connectionString, IDbosSerializer serializer, StatementLog? log = null)
    {
        _connectionString = connectionString;
        _log = log;
        DbConnection Factory() => NewConnection();

        WorkflowDao = new SqliteWorkflowDao(Factory);
        StepsDao = new SqliteStepsDao(Factory);
        QueuesDao = new SqliteQueuesDao(Factory);
        NotificationsDao = new SqliteNotificationsDao(Factory);
        SchedulesDao = new SqliteSchedulesDao(Factory, serializer);
        StreamsDao = new SqliteStreamsDao(Factory);
        EventDispatchKvDao = new SqliteEventDispatchKvDao(Factory);
    }

    private SqliteConnection NewConnection() =>
        _log is null ? new SqliteConnection(_connectionString) : new CountingSqliteConnection(_connectionString, _log);

    protected override async Task<DbConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = NewConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        return connection;
    }

    public override Task StartAsync(CancellationToken ct = default)
    {
        Started = true;
        return Task.CompletedTask;
    }

    public override ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    // Never the scheduler's leader: the tests that use this database run no schedules.
    public override Task<IAsyncDisposable?> TryAcquireSchedulerLeaderLockAsync(string key, CancellationToken ct = default) =>
        Task.FromResult<IAsyncDisposable?>(null);

    protected override bool IsRetryable(Exception exception) =>
        exception is SqliteException { SqliteErrorCode: 5 or 6 };
}
