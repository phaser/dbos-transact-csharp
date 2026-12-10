using Dbos.Transact.Database;
using Microsoft.Data.Sqlite;

namespace Dbos.Transact.Tests.Database;

public class RecoveryAttemptCountTests
{
    [Fact]
    public void TheLargestLimitIsFirstExhaustedAtTheLargestStoredCount()
    {
        Assert.Equal(int.MaxValue, RecoveryAttemptCount.MaxStored);
        Assert.Equal(2_147_483_645, RecoveryAttemptCount.MaxSettableLimit);
        // A workflow is dead-lettered once its count passes MaxRecoveryAttempts + 1.
        Assert.Equal(RecoveryAttemptCount.MaxStored, RecoveryAttemptCount.MaxSettableLimit + 2);
    }

    [Theory]
    [InlineData(0L, 0)]
    [InlineData(3L, 3)]
    [InlineData(2_147_483_646L, 2_147_483_646)]
    [InlineData(2_147_483_647L, int.MaxValue)]
    [InlineData(2_147_483_648L, int.MaxValue)]
    [InlineData(long.MaxValue, int.MaxValue)]
    public void AStoredCountReadsBackWithinAnInt(long stored, int read) =>
        Assert.Equal(read, RecoveryAttemptCount.FromStored(stored));

    // Evaluated by SQLite; the executor tests run it in both dialects' writes. A NULL count counts as 0, and nothing is
    // added at or past the cap, so the sum never passes it and a 64-bit maximum cannot overflow.
    [Theory]
    [InlineData(null, 1, 1L)]
    [InlineData(null, 0, 0L)]
    [InlineData(0L, 1, 1L)]
    [InlineData(2_147_483_646L, 1, 2_147_483_647L)]
    [InlineData(2_147_483_647L, 1, 2_147_483_647L)]
    [InlineData(2_147_483_647L, 0, 2_147_483_647L)]
    [InlineData(2_147_483_648L, 0, 2_147_483_647L)]
    [InlineData(long.MaxValue, 1, 2_147_483_647L)]
    public void AnIncrementCountsNullAsZeroAndStopsAtTheCapBeforeAdding(long? stored, int increment, long written)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {RecoveryAttemptCount.IncrementedSql("@count", "@increment")}";
        command.Parameters.AddWithValue("@count", (object?)stored ?? DBNull.Value);
        command.Parameters.AddWithValue("@increment", increment);

        Assert.Equal(written, Assert.IsType<long>(command.ExecuteScalar()));
    }
}
