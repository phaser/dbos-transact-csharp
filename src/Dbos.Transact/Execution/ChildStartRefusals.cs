using System.Text.Json;
using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;

namespace Dbos.Transact.Execution;

/// <summary>
/// Rebuilds a child start's refusal that a parent recorded, for its replay: the same type, with the child's ID, as the
/// first start threw it. The record holds the refusal as the parent's serializer wrote it, and neither built-in
/// serializer rebuilds these types by itself (they have no constructor from a message alone), so the type is read from
/// the record and the fields come from the record: the child ID, the message, and for a deduplication refusal the queue
/// name and deduplication ID recorded beside it.
/// </summary>
internal static class ChildStartRefusals
{
    /// <summary>
    /// The refusal to throw for <paramref name="recordedError" />: a <see cref="DbosConflictingWorkflowException" /> with
    /// its recorded message, or a <see cref="DbosQueueDuplicatedException" /> with the queue name and deduplication ID
    /// recorded in <paramref name="recordedOutput" /> (whatever the replaying call passes). A record of another type, a
    /// deduplication refusal without its recorded fields, or a record in a serialization other than the built-in ones,
    /// is thrown as its serializer rebuilds it.
    /// </summary>
    public static Exception Replay(
        string recordedError,
        string? recordedOutput,
        string? serialization,
        IDbosSerializer configured,
        string childWorkflowId)
    {
        var reader = DbosSerializers.Named(serialization, configured)
            ?? throw new InvalidOperationException(
                $"The start of child workflow {childWorkflowId} was refused and recorded with serialization '{serialization}', which this executor does not know.");

        var header = Header(recordedError, reader);
        if (header is { } h)
        {
            if (IsType<DbosConflictingWorkflowException>(h.TypeName))
                return DbosConflictingWorkflowException.Recorded(childWorkflowId, h.Message ?? string.Empty);
            if (IsType<DbosQueueDuplicatedException>(h.TypeName) && DeduplicationFields(recordedOutput, reader) is { } fields)
                return new DbosQueueDuplicatedException(childWorkflowId, fields.QueueName, fields.DeduplicationId);
        }

        return reader.DeserializeException(recordedError)
            ?? new InvalidOperationException($"The start of child workflow {childWorkflowId} was refused.");
    }

    // The queue name and deduplication ID that WorkflowDao recorded as a list of two strings: the JSON serializer reads
    // it back as an object array, the portable one as a JSON array.
    private static (string QueueName, string DeduplicationId)? DeduplicationFields(string? recordedOutput, IDbosSerializer reader)
    {
        if (recordedOutput is null)
            return null;
        return reader.Deserialize(recordedOutput) switch
        {
            object?[] { Length: 2 } fields when fields[0] is string queueName && fields[1] is string deduplicationId
                => (queueName, deduplicationId),
            JsonElement { ValueKind: JsonValueKind.Array } array when array.GetArrayLength() == 2
                && array[0].ValueKind == JsonValueKind.String && array[1].ValueKind == JsonValueKind.String
                => (array[0].GetString()!, array[1].GetString()!),
            _ => null,
        };
    }

    // The recorded type's name and message, for the two built-in formats.
    private static (string TypeName, string? Message)? Header(string error, IDbosSerializer reader) =>
        reader switch
        {
            DbosJsonSerializer => DbosJsonSerializer.ReadExceptionHeader(error),
            DbosPortableSerializer portable => portable.DeserializeException(error) is PortableWorkflowException p
                ? (p.ErrorName, p.Message)
                : null,
            _ => null,
        };

    // The JSON format records the full type name, the portable one the simple name.
    private static bool IsType<T>(string typeName) =>
        typeName == typeof(T).FullName || typeName == typeof(T).Name;
}
