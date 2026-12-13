using System.Data;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// A SQLite connection that adds the text of every command it executes to a <see cref="StatementLog" />. Every command
/// the SQLite DAOs run comes from the connection's <see cref="CreateCommand" /> (Dapper's, and the driver's own BEGIN
/// and COMMIT), and every execution goes through <see cref="SqliteCommand.ExecuteReader(CommandBehavior)" />
/// (ExecuteNonQuery and ExecuteScalar read through it), so each execution is logged once.
/// </summary>
public sealed class CountingSqliteConnection(string connectionString, StatementLog log) : SqliteConnection(connectionString)
{
    public override SqliteCommand CreateCommand() =>
        new CountingSqliteCommand(log)
        {
            Connection = this,
            CommandTimeout = DefaultTimeout,
            Transaction = Transaction,
        };

    private sealed class CountingSqliteCommand(StatementLog log) : SqliteCommand
    {
        public override SqliteDataReader ExecuteReader(CommandBehavior behavior)
        {
            log.Add(CommandText);
            return base.ExecuteReader(behavior);
        }
    }
}
