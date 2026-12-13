using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Workflow.Internal;

// The one encoder and decoder of a recorded wait's row (issue #109): what a replay reads back, which rows it refuses,
// and the stored form, settled with the owner's choice (the plain pair, the name reserved).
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
        // A serializer of any name, the one that the ends without a payload had before (D110-4) included.
        ["output of a serializer named dbos-wait-end"] = new WaitEnd(WaitEndKind.Success, "child", "\"out\"", "dbos-wait-end"),
        ["error of a serializer named dbos-wait-end"] = new WaitEnd(WaitEndKind.Error, "child", "err", "dbos-wait-end"),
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

    // The stored form of each end: the name DBOS.getResult and the awaited ID; an output or an error as stored, with
    // the name of the serializer that reads it; every other end as a fixed JSON object in the error column, with no
    // serialization name.
    [Theory]
    [InlineData("output", "\"out\"", null, "csharp_stj")]
    [InlineData("null output", null, null, "portable_json")]
    [InlineData("error", null, "err", "portable_json")]
    [InlineData("error without payload", null, "{\"end\":\"error-without-payload\",\"workflowId\":\"child\"}", null)]
    [InlineData("cancelled", null, "{\"end\":\"cancelled\",\"workflowId\":\"child\"}", null)]
    [InlineData("dead-lettered", null, "{\"end\":\"dead-lettered\",\"workflowId\":\"child\"}", null)]
    [InlineData("missing", null, "{\"end\":\"missing\",\"workflowId\":\"child\"}", null)]
    public void EachEndIsStoredInItsFixedForm(string name, string? output, string? error, string? serialization)
    {
        var record = RecordedWait.Encode("parent", 3, Ends[name]);

        Assert.Equal(new StepResult("parent", 3, "DBOS.getResult", output, error, "child", serialization), record);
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

    // A record with no serialization name holds one of the ends without a payload (D110-4): one that holds none is
    // refused, not read as a value or an error.
    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"end\":\"later\",\"workflowId\":\"child\"}")]
    public void ARecordWithoutASerializationNameAndNoReadableEndIsRefused(string? error)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RecordedWait.Decode("parent", 3, "child",
            new WaitRecordRead("PENDING", "t", true, RecordedWait.FunctionName, Output: "\"out\"", Error: error, ChildWorkflowId: "child")));

        Assert.StartsWith("The wait recorded at 3 of workflow parent has ", ex.Message, StringComparison.Ordinal);
    }

    // The end of a record with no serialization name names the workflow it is the end of; the row's awaited ID is
    // checked against the wait's target, and the end must name that same workflow (D110-9): a known end for no
    // workflow or for another one is refused, never given as a typed end for the wrong ID.
    [Theory]
    [InlineData("{\"end\":\"cancelled\"}")]
    [InlineData("{\"end\":\"cancelled\",\"workflowId\":null}")]
    [InlineData("{\"end\":\"missing\",\"workflowId\":\"other\"}")]
    [InlineData("{\"end\":\"dead-lettered\",\"workflowId\":\"CHILD\"}")]
    [InlineData("{\"end\":\"error-without-payload\",\"workflowId\":\"\"}")]
    public void ARecordWithoutASerializationNameWhoseEndNamesAnotherWorkflowIsRefused(string error)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RecordedWait.Decode("parent", 3, "child",
            new WaitRecordRead("PENDING", "t", true, RecordedWait.FunctionName, Output: null, Error: error, ChildWorkflowId: "child")));

        Assert.StartsWith("The wait recorded at 3 of workflow parent has an end for another workflow: ", ex.Message, StringComparison.Ordinal);
    }

    private static WaitRecordRead RowOf(StepResult record) => new(
        "PENDING", "t", true, record.FunctionName, record.Output, record.Error, record.ChildWorkflowId, record.Serialization);
}
