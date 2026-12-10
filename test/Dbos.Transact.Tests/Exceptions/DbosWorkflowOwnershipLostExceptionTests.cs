using Dbos.Transact.Exceptions;

namespace Dbos.Transact.Tests.Exceptions;

public class DbosWorkflowOwnershipLostExceptionTests
{
    [Fact]
    public void Constructor_SetsWorkflowIdAndNamesItInTheMessage()
    {
        var ex = new DbosWorkflowOwnershipLostException("wf-1");
        Assert.Equal("wf-1", ex.WorkflowId);
        Assert.Contains("wf-1", ex.Message);
        Assert.IsAssignableFrom<DbosException>(ex);
    }
}
