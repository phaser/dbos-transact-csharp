using Microsoft.Data.Sqlite;
using Npgsql;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// Fixture SQL: makes a CANCELLED workflow without a queue PENDING, as the resume did until #125. The resume now returns
/// the workflow to a queue, so no public call writes such a row, but a row that an earlier version resumed can still be
/// found. Only the status and <c>updated_at</c> change, as in that resume. The row must already hold no owner token, so
/// the cancel's revocation stays part of what a test checks, not the fixture's work. Throws unless exactly one CANCELLED
/// row with no owner token and no queue changed.
/// </summary>
internal static class PendingWithNoToken
{
    private const string Where =
        "WHERE workflow_uuid = @id AND status = 'CANCELLED' AND owner_xid IS NULL AND queue_name IS NULL";

    public static async Task OnPostgresAsync(string connectionString, string schema, string workflowId)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"UPDATE \"{schema}\".workflow_status SET status = 'PENDING', " +
            $"updated_at = (EXTRACT(epoch FROM now()) * 1000::numeric)::bigint {Where}",
            conn);
        cmd.Parameters.AddWithValue("id", workflowId);
        Check(await cmd.ExecuteNonQueryAsync(), workflowId);
    }

    public static async Task OnSqliteAsync(string connectionString, string workflowId)
    {
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "UPDATE workflow_status SET status = 'PENDING', " +
            $"updated_at = (CAST(strftime('%s', 'now') AS INTEGER) * 1000) {Where}";
        cmd.Parameters.AddWithValue("@id", workflowId);
        Check(await cmd.ExecuteNonQueryAsync(), workflowId);
    }

    private static void Check(int changed, string workflowId)
    {
        if (changed != 1)
            throw new InvalidOperationException(
                $"Workflow {workflowId}: {changed} CANCELLED rows with no owner token and no queue changed, 1 expected.");
    }
}
