using Dbos.Transact.Database;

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
}
