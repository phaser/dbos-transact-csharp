using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Workflow.Internal;

// The one encoder and decoder of a recorded wait's row (issue #109). The stored shape is provisional, so these tests
// pin only what a replay reads back, and which rows it refuses; not the stored form.
public sealed class RecordedWaitTests
{
    private static readonly Dictionary<string, WaitEnd> Ends = new()
    {
        ["output"] = new WaitEnd(WaitEndKind.Success, "child", "\"out\"", "csharp_stj"),
        ["null output"] = new WaitEnd(WaitEndKind.Success, "child", null, "portable_json"),
        ["error"] = new WaitEnd(WaitEndKind.Error, "child", "err", "portable_json"),
        ["error without payload"] = new WaitEnd(WaitEndKind.ErrorWithoutPayload, "child"),
        ["cancelled"] = new WaitEnd(WaitEndKind.Cancelled, "child"),
        ["dead-lettered"] = new WaitEnd(WaitEndKind.DeadLettered, "child"),
        ["missing"] = new WaitEnd(WaitEndKind.Missing, "child"),
    };

    public static TheoryData<string> EndNames() => [.. Ends.Keys];

    [Theory]
    [MemberData(nameof(EndNames))]
    public void AReplayReadsBackTheRecordedEnd(string name)
    {
        var end = Ends[name];
        var record = RecordedWait.Encode("parent", 3, end);

        Assert.Equal(("parent", 3, RecordedWait.FunctionName, "child"),
            (record.WorkflowId, record.StepId, record.FunctionName, record.ChildWorkflowId));
        Assert.Equal(end, RecordedWait.Decode("parent", 3, "child", RowOf(record)));
    }

    [Fact]
    public void AStepsRowIsRefusedNamingBothKinds()
    {
        var ex = Assert.Throws<DbosUnexpectedStepException>(() => RecordedWait.Decode("parent", 3, "child",
            new WaitRecordRead("PENDING", "t", true, "AddOneAsync", Output: "1")));

        Assert.Equal(("parent", 3), (ex.WorkflowId, ex.StepId));
        Assert.Equal(("DBOS.getResult (a recorded wait)", "AddOneAsync (a step)"), (ex.AttemptedName, ex.RecordedName));
    }

    [Fact]
    public void AChildStartsRowIsRefusedNamingBothKinds()
    {
        var ex = Assert.Throws<DbosUnexpectedStepException>(() => RecordedWait.Decode("parent", 3, "child",
            new WaitRecordRead("PENDING", "t", true, "child-workflow", ChildWorkflowId: "child")));

        Assert.Equal(("DBOS.getResult (a recorded wait)", "child-workflow (a child workflow start)"), (ex.AttemptedName, ex.RecordedName));
    }

    [Fact]
    public void AWaitOnAnotherWorkflowIsRefusedNamingBothTargets()
    {
        var record = RecordedWait.Encode("parent", 3, new WaitEnd(WaitEndKind.Cancelled, "other"));

        var ex = Assert.Throws<DbosUnexpectedStepException>(() => RecordedWait.Decode("parent", 3, "child", RowOf(record)));

        Assert.Equal(("DBOS.getResult (a recorded wait of child)", "DBOS.getResult (a recorded wait of other)"),
            (ex.AttemptedName, ex.RecordedName));
    }

    [Theory]
    [InlineData("DBOS.getResult", "child", true)]
    [InlineData("DBOS.getResult", null, false)]
    [InlineData("dbos.getresult", "child", false)]
    [InlineData("child-workflow", "child", false)]
    [InlineData(null, "child", false)]
    public void AWaitIsItsNameWithAnAwaitedWorkflow(string? functionName, string? childWorkflowId, bool isWait) =>
        Assert.Equal(isWait, RecordedWait.IsWait(functionName, childWorkflowId));

    private static WaitRecordRead RowOf(StepResult record) => new(
        "PENDING", "t", true, record.FunctionName, record.Output, record.Error, record.ChildWorkflowId, record.Serialization);
}
