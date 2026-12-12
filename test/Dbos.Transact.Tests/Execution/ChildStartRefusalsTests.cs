using Dbos.Transact.Exceptions;
using Dbos.Transact.Execution;
using Dbos.Transact.Json;

namespace Dbos.Transact.Tests.Execution;

// A child start's recorded refusal, replayed with its type and its recorded fields, from both built-in serializations
// (the parent's row decides which one wrote it, not the replaying executor's own).
public sealed class ChildStartRefusalsTests
{
    // As WorkflowDao records them.
    private static readonly object?[] RecordedFields = ["recorded-queue", "recorded-dedup"];
    private static readonly object?[] OneField = ["only-one"];
    private static readonly object?[] NotStrings = [1, 2];

    public static TheoryData<string> Serializations => new() { DbosJsonSerializer.SerializerName, DbosPortableSerializer.SerializerName };

    private static IDbosSerializer Writer(string serialization) =>
        serialization == DbosJsonSerializer.SerializerName ? DbosJsonSerializer.Instance : DbosPortableSerializer.Instance;

    // The executor's own serializer is the other one: the record's serialization is what is read.
    private static IDbosSerializer Other(string serialization) =>
        serialization == DbosJsonSerializer.SerializerName ? DbosPortableSerializer.Instance : DbosJsonSerializer.Instance;

    [Theory, MemberData(nameof(Serializations))]
    public void AConflictIsReplayedWithItsTypeAndRecordedMessage(string serialization)
    {
        var writer = Writer(serialization);
        var first = new DbosConflictingWorkflowException("child-1", "Workflow already exists with function name 'other'.");

        var replayed = ChildStartRefusals.Replay(writer.SerializeException(first)!, null, serialization, Other(serialization), "child-1");

        var conflict = Assert.IsType<DbosConflictingWorkflowException>(replayed);
        Assert.Equal(("child-1", first.Message), (conflict.WorkflowId, conflict.Message));
    }

    [Theory, MemberData(nameof(Serializations))]
    public void ADeduplicationRefusalIsReplayedWithItsRecordedQueueAndDeduplicationId(string serialization)
    {
        var writer = Writer(serialization);
        var first = new DbosQueueDuplicatedException("child-2", "recorded-queue", "recorded-dedup");
        var output = writer.Serialize(RecordedFields);

        var replayed = ChildStartRefusals.Replay(writer.SerializeException(first)!, output, serialization, Other(serialization), "child-2");

        var duplicated = Assert.IsType<DbosQueueDuplicatedException>(replayed);
        Assert.Equal(("child-2", "recorded-queue", "recorded-dedup"), (duplicated.WorkflowId, duplicated.QueueName, duplicated.DeduplicationId));
        Assert.Equal(first.Message, duplicated.Message);
    }

    // Without its recorded fields (or with fields of another shape) a deduplication refusal is not rebuilt from guesses:
    // it is thrown as the record's serializer rebuilds it.
    [Theory, MemberData(nameof(Serializations))]
    public void ADeduplicationRefusalWithoutItsFieldsIsThrownAsItsSerializerRebuildsIt(string serialization)
    {
        var writer = Writer(serialization);
        var recorded = writer.SerializeException(new DbosQueueDuplicatedException("child-3", "q", "d"))!;

        foreach (var output in new[] { null, writer.Serialize(OneField), writer.Serialize(NotStrings), writer.Serialize(42) })
        {
            var replayed = ChildStartRefusals.Replay(recorded, output, serialization, Other(serialization), "child-3");
            Assert.IsNotType<DbosQueueDuplicatedException>(replayed);
            Assert.Equal(writer.DeserializeException(recorded)!.GetType(), replayed.GetType());
        }
    }

    [Fact]
    public void ARecordInAnUnknownSerializationIsRefused()
    {
        var recorded = DbosJsonSerializer.Instance.SerializeException(new DbosConflictingWorkflowException("child-4", "m"))!;

        var refused = Assert.Throws<InvalidOperationException>(
            () => ChildStartRefusals.Replay(recorded, null, "not-a-serialization", DbosJsonSerializer.Instance, "child-4"));
        Assert.Contains("'not-a-serialization'", refused.Message);
    }
}
