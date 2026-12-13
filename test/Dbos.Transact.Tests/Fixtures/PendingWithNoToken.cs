using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// Fixture SQL: makes a CANCELLED workflow PENDING with no owner token, the row that a recovery start or a flagged
/// start may take. The resume wrote such a row for a workflow without a queue until #125; it now returns the workflow to
/// a queue, so no public call writes one, but a row that an earlier version resumed can still be found. Throws unless
/// exactly one CANCELLED row changed.
/// </summary>
internal static class PendingWithNoToken
{
    private const string Set = "SET status = 'PENDING', owner_xid = NULL WHERE workflow_uuid = @id AND status = 'CANCELLED'";

    public static async Task OnPostgresAsync(string connectionString, string schema, string workflowId)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"UPDATE \"{schema}\".workflow_status {Set}", conn);
        cmd.Parameters.AddWithValue("id", workflowId);
        Check(await cmd.ExecuteNonQueryAsync(), workflowId);
    }

    public static async Task OnSqliteAsync(string connectionString, string workflowId)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE workflow_status {Set}";
        cmd.Parameters.AddWithValue("@id", workflowId);
        Check(await cmd.ExecuteNonQueryAsync(), workflowId);
    }

    private static void Check(int changed, string workflowId)
    {
        if (changed != 1)
            throw new InvalidOperationException($"Workflow {workflowId}: {changed} CANCELLED rows changed, 1 expected.");
    }
}
