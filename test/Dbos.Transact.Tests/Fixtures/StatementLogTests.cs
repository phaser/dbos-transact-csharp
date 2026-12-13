namespace Dbos.Transact.Tests.Fixtures;

public sealed class StatementLogTests
{
    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("  select status FROM workflow_status")]
    [InlineData("\n            INSERT INTO operation_outputs VALUES (1)")]
    [InlineData("UPDATE workflow_status SET status = 'CANCELLED'")]
    [InlineData("DELETE FROM workflow_status")]
    [InlineData("WITH owner AS (SELECT 1) INSERT INTO t SELECT 1")]
    [InlineData("SELECT")]
    public void ADataStatementCounts(string text) => Assert.True(StatementLog.IsDataStatement(text));

    [Theory]
    [InlineData("BEGIN")]
    [InlineData("BEGIN IMMEDIATE;")]
    [InlineData("COMMIT;")]
    [InlineData("ROLLBACK")]
    [InlineData("SAVEPOINT s1")]
    [InlineData("PRAGMA foreign_keys = 1;")]
    [InlineData("SELECTED")]
    [InlineData("WITHOUT")]
    [InlineData("")]
    public void TransactionControlPragmasAndOtherWordsDoNotCount(string text) =>
        Assert.False(StatementLog.IsDataStatement(text));

    [Fact]
    public void ItKeepsEveryTextInOrderAndCountsOnlyTheDataStatements()
    {
        var log = new StatementLog();

        log.Add("BEGIN");
        log.Add("SELECT 1");
        log.Add("INSERT INTO t VALUES (1)");
        log.Add("COMMIT");

        Assert.Equal(["BEGIN", "SELECT 1", "INSERT INTO t VALUES (1)", "COMMIT"], log.All);
        Assert.Equal(["SELECT 1", "INSERT INTO t VALUES (1)"], log.Statements);
        log.Clear();
        Assert.Empty(log.All);
    }

    [Fact]
    public void WithAConditionItKeepsOnlyTheTextsSentWhileItHolds()
    {
        var keep = false;
        var log = new StatementLog { When = () => keep };

        log.Add("SELECT 1");
        keep = true;
        log.Add("SELECT 2");

        Assert.Equal(["SELECT 2"], log.All);
    }
}
