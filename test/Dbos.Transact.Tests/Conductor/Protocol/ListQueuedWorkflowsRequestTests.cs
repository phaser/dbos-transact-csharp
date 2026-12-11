using Dbos.Transact.Conductor.Protocol;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Conductor.Protocol;

public class ListQueuedWorkflowsRequestTests
{
    // The stored spelling, which the other DBOS runtimes send, and the .NET name, which earlier clients of this library send.
    [Theory]
    [InlineData("PENDING", WorkflowState.Pending)]
    [InlineData("MAX_RECOVERY_ATTEMPTS_EXCEEDED", WorkflowState.MaxRecoveryAttemptsExceeded)]
    [InlineData("MaxRecoveryAttemptsExceeded", WorkflowState.MaxRecoveryAttemptsExceeded)]
    public void AsInput_Status_ParsesTheStoredSpellingAndTheDotNetName(string status, WorkflowState expected)
    {
        var req = new ListQueuedWorkflowsRequest { Body = new ListQueuedWorkflowsRequest.QueuedWorkflowsBody { Status = [status] } };
        Assert.Equal([expected], req.AsInput().Status);
    }

    [Fact]
    public void AsInput_InvalidStatus_ThrowsArgumentException()
    {
        var req = new ListQueuedWorkflowsRequest { Body = new ListQueuedWorkflowsRequest.QueuedWorkflowsBody { Status = ["NotAState"] } };
        Assert.Throws<ArgumentException>(() => req.AsInput());
    }
}
