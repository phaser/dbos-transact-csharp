using Dbos.Transact.Exceptions;
using Dbos.Transact.Json;

namespace Dbos.Transact.Workflow.Internal;

/// <summary>The kinds of end that a wait for a workflow's result gives.</summary>
internal enum WaitEndKind
{
    /// <summary>The workflow returned: <see cref="WaitEnd.Payload" /> is its output, as its row stores it.</summary>
    Success,

    /// <summary>The workflow failed: <see cref="WaitEnd.Payload" /> is its error, as its row stores it.</summary>
    Error,

    /// <summary>The workflow's row says ERROR but stores no error.</summary>
    ErrorWithoutPayload,

    /// <summary>The workflow was cancelled.</summary>
    Cancelled,

    /// <summary>The workflow was dead-lettered: it passed its recovery attempts.</summary>
    DeadLettered,

    /// <summary>The workflow's row is gone (only a recorded wait on a child start's handle ends so: issue #109).</summary>
    Missing,
}

/// <summary>
/// The end of an awaited workflow, read from its row: the one place where a row's end becomes what a wait gives. A
/// direct wait (<see cref="Database.SystemDatabase.AwaitWorkflowResultAsync{T}" />) gives it at once; a recorded wait
/// records it first, and its replay gives the recorded end (<see cref="RecordedWait" />).
/// </summary>
/// <param name="Kind">The kind of end.</param>
/// <param name="WorkflowId">The awaited workflow.</param>
/// <param name="Payload">The stored output (<see cref="WaitEndKind.Success" />) or error (<see cref="WaitEndKind.Error" />).</param>
/// <param name="Codec">
/// The name of the serializer that reads <see cref="Payload" />: the row's own, or for a row stored without one the
/// configured serializer's, frozen when the end is read.
/// </param>
internal sealed record WaitEnd(WaitEndKind Kind, string WorkflowId, string? Payload = null, string? Codec = null)
{
    /// <summary>
    /// The end that the row gives, or null while the workflow has not ended. The output or error is read with the
    /// serialization recorded on the row (<paramref name="serializer" /> for a row recorded without one); a
    /// serialization that <paramref name="serializer" /> does not know throws
    /// <see cref="DbosUnknownSerializationException" />, with nothing decoded.
    /// </summary>
    public static WaitEnd? FromRow(
        string workflowId, string status, string? output, string? error, string? serialization, IDbosSerializer serializer)
    {
        var state = WorkflowStateExtensions.ParseDbStatus(status);
        switch (state)
        {
            case WorkflowState.Success:
                return new WaitEnd(WaitEndKind.Success, workflowId, output, ReaderOf(workflowId, serialization, serializer).Name);
            case WorkflowState.Error:
                var reader = ReaderOf(workflowId, serialization, serializer);
                return error is null
                    ? new WaitEnd(WaitEndKind.ErrorWithoutPayload, workflowId)
                    : new WaitEnd(WaitEndKind.Error, workflowId, error, reader.Name);
            case WorkflowState.Cancelled:
                return new WaitEnd(WaitEndKind.Cancelled, workflowId);
            case WorkflowState.MaxRecoveryAttemptsExceeded:
                return new WaitEnd(WaitEndKind.DeadLettered, workflowId);
            default:
                return null;
        }
    }

    /// <summary>The end as <typeparamref name="T" />: see <see cref="Give(Type, IDbosSerializer)" />.</summary>
    public T Give<T>(IDbosSerializer serializer) => (T)Give(typeof(T), serializer)!;

    /// <summary>
    /// The output, decoded and coerced to <paramref name="type" />; any other end throws: the decoded error (with the
    /// decoder's limits), <see cref="InvalidOperationException" /> for an error without a payload,
    /// <see cref="DbosAwaitedWorkflowCancelledException" />, <see cref="DbosMaxRecoveryAttemptsExceededException" />
    /// with an unknown limit (the row does not store it), or <see cref="DbosNonExistentWorkflowException" />.
    /// </summary>
    public object? Give(Type type, IDbosSerializer serializer) => Kind switch
    {
        WaitEndKind.Success => ArgumentCoercion.CoerceValue(ReaderOf(WorkflowId, Codec, serializer).Deserialize(Payload), type),
        WaitEndKind.Error => throw ReaderOf(WorkflowId, Codec, serializer).DeserializeException(Payload) ?? NoPayload(),
        WaitEndKind.ErrorWithoutPayload => throw NoPayload(),
        WaitEndKind.Cancelled => throw new DbosAwaitedWorkflowCancelledException(WorkflowId),
        WaitEndKind.DeadLettered => throw new DbosMaxRecoveryAttemptsExceededException(WorkflowId),
        WaitEndKind.Missing => throw new DbosNonExistentWorkflowException(WorkflowId),
        _ => throw new InvalidOperationException($"Unknown end {Kind} of workflow {WorkflowId}."),
    };

    private InvalidOperationException NoPayload() => new($"Workflow {WorkflowId} failed with no error payload.");

    // The serializer that wrote the row's output or error, which is not the caller's for a portable row. Never the
    // caller's in place of one it does not know: its decoder would read another format.
    private static IDbosSerializer ReaderOf(string workflowId, string? serialization, IDbosSerializer serializer) =>
        DbosSerializers.Named(serialization, serializer)
        ?? throw new DbosUnknownSerializationException(workflowId, serialization!);
}
