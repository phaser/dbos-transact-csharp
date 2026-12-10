namespace Dbos.Transact.Exceptions;

/// <summary>
/// Thrown when a workflow was recorded with a serialization this executor does not know. It is a gap of this executor,
/// as a missing registration is, not a fault of the recorded data: nothing is decoded or written, and an executor that
/// knows the serialization can read the workflow.
/// </summary>
public sealed class DbosUnknownSerializationException : DbosException
{
    public string WorkflowId { get; }
    public string Serialization { get; }

    public DbosUnknownSerializationException(string workflowId, string serialization)
        : base($"Workflow {workflowId} was recorded with serialization '{serialization}', which this executor does not know.")
    {
        WorkflowId = workflowId;
        Serialization = serialization;
    }
}
