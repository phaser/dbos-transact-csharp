using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Workflow.Internal;

public sealed class WaitEndTests
{
    private static readonly DbosJsonSerializer Configured = DbosJsonSerializer.Instance;

    [Theory]
    [InlineData(WorkflowState.Pending)]
    [InlineData(WorkflowState.Enqueued)]
    [InlineData(WorkflowState.Delayed)]
    public void ARowThatHasNotEndedGivesNoEnd(WorkflowState state) =>
        Assert.Null(WaitEnd.FromRow("w", state.ToDbString(), "5", null, null, Configured));

    [Fact]
    public void AReturnedRowGivesItsOutputAsStoredWithTheNameOfItsReader()
    {
        var own = WaitEnd.FromRow("w", "SUCCESS", "out", null, DbosPortableSerializer.SerializerName, Configured);
        var none = WaitEnd.FromRow("w", "SUCCESS", "out", null, null, Configured);

        Assert.Equal(new WaitEnd(WaitEndKind.Success, "w", "out", DbosPortableSerializer.SerializerName), own);
        Assert.Equal(new WaitEnd(WaitEndKind.Success, "w", "out", DbosJsonSerializer.SerializerName), none);
    }

    [Fact]
    public void AFailedRowGivesItsErrorAsStoredAndOneWithoutAnErrorSaysSo()
    {
        Assert.Equal(new WaitEnd(WaitEndKind.Error, "w", "err", DbosJsonSerializer.SerializerName),
            WaitEnd.FromRow("w", "ERROR", null, "err", null, Configured));
        Assert.Equal(new WaitEnd(WaitEndKind.ErrorWithoutPayload, "w"), WaitEnd.FromRow("w", "ERROR", null, null, null, Configured));
    }

    [Fact]
    public void ACancelledOrDeadLetteredRowGivesThatEnd()
    {
        Assert.Equal(new WaitEnd(WaitEndKind.Cancelled, "w"), WaitEnd.FromRow("w", "CANCELLED", null, null, null, Configured));
        Assert.Equal(new WaitEnd(WaitEndKind.DeadLettered, "w"),
            WaitEnd.FromRow("w", "MAX_RECOVERY_ATTEMPTS_EXCEEDED", null, null, null, Configured));
    }

    // Never the configured serializer in place of one it does not know: its decoder would read another format.
    [Theory]
    [InlineData("SUCCESS")]
    [InlineData("ERROR")]
    public void AnEndStoredWithAnUnknownSerializationThrowsWithNothingDecoded(string status)
    {
        var ex = Assert.Throws<DbosUnknownSerializationException>(
            () => WaitEnd.FromRow("w", status, "out", "err", "a-later-codec", Configured));
        Assert.Equal(("w", "a-later-codec"), (ex.WorkflowId, ex.Serialization));
    }

    [Fact]
    public void AReturnedEndGivesItsOutputDecodedAndCoercedToTheAskedType()
    {
        var end = new WaitEnd(WaitEndKind.Success, "w", Configured.Serialize(7), Configured.Name);

        Assert.Equal(7, end.Give<int>(Configured));
        Assert.Equal(7L, end.Give(typeof(long), Configured));
    }

    [Fact]
    public void AFailedEndThrowsItsDecodedError()
    {
        var end = new WaitEnd(WaitEndKind.Error, "w", Configured.SerializeException(new InvalidOperationException("no")), Configured.Name);

        var ex = Assert.Throws<InvalidOperationException>(() => end.Give<int>(Configured));
        Assert.Equal("no", ex.Message);
    }

    [Fact]
    public void EveryOtherEndThrowsItsException()
    {
        Assert.Equal("Workflow w failed with no error payload.",
            Assert.Throws<InvalidOperationException>(() => new WaitEnd(WaitEndKind.ErrorWithoutPayload, "w").Give<int>(Configured)).Message);
        Assert.Throws<DbosAwaitedWorkflowCancelledException>(() => new WaitEnd(WaitEndKind.Cancelled, "w").Give<int>(Configured));
        var dead = Assert.Throws<DbosMaxRecoveryAttemptsExceededException>(() => new WaitEnd(WaitEndKind.DeadLettered, "w").Give<int>(Configured));
        Assert.False(dead.IsMaxRetriesKnown);
        Assert.Throws<DbosNonExistentWorkflowException>(() => new WaitEnd(WaitEndKind.Missing, "w").Give<int>(Configured));
    }
}
