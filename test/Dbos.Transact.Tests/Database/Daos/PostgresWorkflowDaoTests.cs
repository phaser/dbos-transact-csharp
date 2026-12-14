using Dbos.Transact.Database;
using Dbos.Transact.Migrations;
using Dbos.Transact.Postgres.Database;
using Dbos.Transact.Postgres.Database.Daos;
using Dbos.Transact.Tests.Fixtures;
using Dbos.Transact.Workflow;
using Npgsql;

namespace Dbos.Transact.Tests.Database.Daos;

[Collection("Postgres")]
public sealed class PostgresWorkflowDaoTests : IClassFixture<PostgresFixture>
{
    // Each test gets its own schema, so the workflows of one test never show in the list of another.
    // xUnit makes a new instance per test, so this differs per test.
    private readonly string _schema = $"dbos_wf_dao_pg_test_{Guid.NewGuid():N}";

    private readonly PostgresFixture _fixture;

    public PostgresWorkflowDaoTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<SystemDatabase> CreateAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        var mgr = new MigrationManager(conn, MigrationManager.SqlDialect.Postgres, _schema);
        await mgr.RunAsync();
        return new PostgresSystemDatabase(_fixture.ConnectionString, _schema);
    }

    private async Task SetStoredStateAsync(string workflowId, WorkflowState state)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE \"{_schema}\".workflow_status SET status = @Status WHERE workflow_uuid = @WorkflowId";
        cmd.Parameters.AddWithValue("Status", state.ToDbString());
        cmd.Parameters.AddWithValue("WorkflowId", workflowId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public async Task ListWorkflows_AFilterByOneStateListsExactlyItsWorkflows()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AFilterByOneStateListsExactlyItsWorkflows(db, SetStoredStateAsync);
    }

    [Fact]
    public async Task ListWorkflows_AFilterByTwoStatesListsTheWorkflowsOfBoth()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AFilterByTwoStatesListsTheWorkflowsOfBoth(db, SetStoredStateAsync);
    }

    [Fact]
    public async Task ListWorkflows_AFilterByMaxRecoveryAttemptsExceededListsItsWorkflow()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AFilterByMaxRecoveryAttemptsExceededListsItsWorkflow(db, SetStoredStateAsync);
    }

    [Fact]
    public async Task ListWorkflows_NoStateFilterListsEveryWorkflow()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.NoStateFilterListsEveryWorkflow(db, SetStoredStateAsync);
    }
    private async Task SetColumnAsync(string workflowId, string column, object? value)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"UPDATE \"{_schema}\".workflow_status SET {column} = @Value WHERE workflow_uuid = @WorkflowId";
        cmd.Parameters.AddWithValue("Value", value ?? DBNull.Value);
        cmd.Parameters.AddWithValue("WorkflowId", workflowId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    public static TheoryData<string> FilterFields => new(WorkflowDaoTests.FilterFields);

    [Theory, MemberData(nameof(FilterFields))]
    public async Task ListWorkflows_AFilterKeepsOnlyTheMatchingWorkflow(string field)
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AFilterKeepsOnlyTheMatchingWorkflow(db, SetColumnAsync, field);
    }

    [Fact]
    public async Task ListWorkflows_AWorkflowIdPrefixMatchesPercentUnderscoreAndBackslashLiterally()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AWorkflowIdPrefixMatchesPercentUnderscoreAndBackslashLiterally(db);
    }

    [Fact]
    public async Task ListWorkflows_QueuesOnlyKeepsTheActiveQueuedWorkflows()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.QueuesOnlyKeepsTheActiveQueuedWorkflows(db, SetColumnAsync);
    }

    [Fact]
    public async Task ListWorkflows_LoadOutputDecidesWhetherOutputAndErrorAreListed()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.LoadOutputDecidesWhetherOutputAndErrorAreListed(db, SetColumnAsync);
    }

    [Fact]
    public async Task ListWorkflows_EmptyFilterListsFilterNothing()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.EmptyFilterListsFilterNothing(db);
    }

    [Fact]
    public async Task ReadWaitRecord_GivesTheParentsFenceAndTheOperationAtItsId()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AWaitRecordReadGivesTheParentsFenceAndTheOperationAtItsId(db, new PostgresWorkflowDao(() => new NpgsqlConnection(_fixture.ConnectionString), _schema));
    }

    [Fact]
    public async Task ReadWaitPoll_GivesTheParentsFenceAndTheAwaitedRow()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AWaitPollGivesTheParentsFenceAndTheAwaitedRow(db, new PostgresWorkflowDao(() => new NpgsqlConnection(_fixture.ConnectionString), _schema));
    }

    [Fact]
    public async Task InsertWaitRecord_InsertsOnlyUnderItsParentsFenceAndOnlyOnce()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AWaitRecordIsInsertedOnlyUnderItsParentsFenceAndOnlyOnce(db, new PostgresWorkflowDao(() => new NpgsqlConnection(_fixture.ConnectionString), _schema), SetStoredStateAsync);
    }

    [Fact]
    public async Task Resume_AResumeMovesOnlyACancelledRow()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AResumeMovesOnlyACancelledRow(db, SetStoredStateAsync);
    }

    [Fact]
    public async Task Resume_AResumeThatMeetsADeduplicationIdOnTheNamedQueueChangesNoRow()
    {
        await using var db = await CreateAsync();
        await WorkflowDaoTests.AResumeThatMeetsADeduplicationIdOnTheNamedQueueChangesNoRow(db);
    }
}
