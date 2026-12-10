using Dbos.Transact.Exceptions;

namespace Dbos.Transact.Tests.Exceptions;

public class DbosUnknownSerializationExceptionTests
{
    [Fact]
    public void Constructor_SetsPropertiesAndNamesTheSerialization()
    {
        var ex = new DbosUnknownSerializationException("wf-1", "py_pickle");
        Assert.Equal("wf-1", ex.WorkflowId);
        Assert.Equal("py_pickle", ex.Serialization);
        Assert.Contains("wf-1", ex.Message);
        Assert.Contains("'py_pickle'", ex.Message);
        Assert.IsAssignableFrom<DbosException>(ex);
    }
}
