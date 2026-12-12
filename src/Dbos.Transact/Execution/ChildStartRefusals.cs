using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;

namespace Dbos.Transact.Execution;

/// <summary>
/// Rebuilds a child start's refusal that a parent recorded, for its replay: the same type, with the child's ID, as the
/// first start threw it. The record holds the refusal as the parent's serializer wrote it, and neither built-in
/// serializer rebuilds these types by itself (they have no constructor from a message alone), so the type is read from
/// the record and the fields come from the recorded child ID and the call.
/// </summary>
internal static class ChildStartRefusals
{
    /// <summary>
    /// The refusal to throw for <paramref name="recordedError" />: a <see cref="DbosConflictingWorkflowException" /> with
    /// its recorded message, or a <see cref="DbosQueueDuplicatedException" /> with the call's queue and deduplication
    /// ID. A record of another type, or in a serialization other than the built-in ones, is thrown as its serializer
    /// rebuilds it.
    /// </summary>
    public static Exception Replay(
        string recordedError,
        string? serialization,
        IDbosSerializer configured,
        string childWorkflowId,
        StartWorkflowOptions options)
    {
        var header = Header(recordedError, serialization, configured);
        if (header is { } h)
        {
            if (IsType<DbosConflictingWorkflowException>(h.TypeName))
                return DbosConflictingWorkflowException.Recorded(childWorkflowId, h.Message ?? string.Empty);
            if (IsType<DbosQueueDuplicatedException>(h.TypeName))
                return new DbosQueueDuplicatedException(
                    childWorkflowId, options.QueueName ?? string.Empty, options.DeduplicationId ?? string.Empty);
        }

        var reader = DbosSerializers.Named(serialization, configured)
            ?? throw new InvalidOperationException(
                $"The start of child workflow {childWorkflowId} was refused and recorded with serialization '{serialization}', which this executor does not know.");
        return reader.DeserializeException(recordedError)
            ?? new InvalidOperationException($"The start of child workflow {childWorkflowId} was refused.");
    }

    // The recorded type's name and message, for the two built-in formats.
    private static (string TypeName, string? Message)? Header(string error, string? serialization, IDbosSerializer configured)
    {
        var reader = DbosSerializers.Named(serialization, configured);
        return reader switch
        {
            DbosJsonSerializer => DbosJsonSerializer.ReadExceptionHeader(error),
            DbosPortableSerializer portable => portable.DeserializeException(error) is PortableWorkflowException p
                ? (p.ErrorName, p.Message)
                : null,
            _ => null,
        };
    }

    // The JSON format records the full type name, the portable one the simple name.
    private static bool IsType<T>(string typeName) =>
        typeName == typeof(T).FullName || typeName == typeof(T).Name;
}
