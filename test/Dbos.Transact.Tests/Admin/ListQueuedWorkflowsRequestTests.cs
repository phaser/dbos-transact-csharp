using Dbos.Transact.Admin;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Admin;

public class ListQueuedWorkflowsRequestTests
{
    // The stored spelling, which the other DBOS runtimes send, and the .NET name, which earlier clients of this library send.
    [Theory]
    [InlineData("PENDING", WorkflowState.Pending)]
    [InlineData("MAX_RECOVERY_ATTEMPTS_EXCEEDED", WorkflowState.MaxRecoveryAttemptsExceeded)]
    [InlineData("MaxRecoveryAttemptsExceeded", WorkflowState.MaxRecoveryAttemptsExceeded)]
    public void AsInput_Status_ParsesTheStoredSpellingAndTheDotNetName(string status, WorkflowState expected)
    {
        var req = new ListQueuedWorkflowsRequest(null, null, null, status, null, null, null, null, null, null, null);
        Assert.Equal([expected], req.AsInput().Status);
    }

    [Fact]
    public void AsInput_InvalidStatus_ThrowsArgumentException()
    {
        var req = new ListQueuedWorkflowsRequest(null, null, null, "NotAState", null, null, null, null, null, null, null);
        Assert.Throws<ArgumentException>(() => req.AsInput());
    }
}
