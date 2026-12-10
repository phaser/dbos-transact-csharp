namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown when the recorded inputs of a workflow cannot be turned into arguments for its registered function: the
/// values do not decode, in a serialization this executor knows, to the function's declared parameter types. An
/// unknown serialization is <see cref="DbosUnknownSerializationException" /> instead.
/// </summary>
public sealed class DbosWorkflowInputsException : DbosException
{
    public string WorkflowId { get; }
    public string? Serialization { get; }

    public DbosWorkflowInputsException(string workflowId, string? serialization, string reason, Exception? innerException = null)
        : base($"The inputs of workflow {workflowId} (serialization '{serialization ?? "unrecorded"}') cannot be read: {reason}", innerException)
    {
        WorkflowId = workflowId;
        Serialization = serialization;
    }
}
