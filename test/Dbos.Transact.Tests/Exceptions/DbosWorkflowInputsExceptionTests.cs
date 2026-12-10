using Dbos.Transact.Exceptions;

namespace Dbos.Transact.Tests.Exceptions;

public class DbosWorkflowInputsExceptionTests
{
    [Fact]
    public void Constructor_SetsPropertiesAndKeepsTheCause()
    {
        var cause = new FormatException("bad");
        var ex = new DbosWorkflowInputsException("wf-1", "portable_json", "not an array", cause);
        Assert.Equal("wf-1", ex.WorkflowId);
        Assert.Equal("portable_json", ex.Serialization);
        Assert.Contains("not an array", ex.Message);
        Assert.Same(cause, ex.InnerException);
        Assert.IsAssignableFrom<DbosException>(ex);
    }
}
