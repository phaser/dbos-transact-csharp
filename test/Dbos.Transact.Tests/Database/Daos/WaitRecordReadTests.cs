using Dbos.Transact.Database.Daos;

namespace Dbos.Transact.Tests.Database.Daos;

public sealed class WaitRecordReadTests
{
    [Fact]
    public void Constructor_SetsAllProperties()
    {
        var read = new WaitRecordRead("PENDING", "token", true, "DBOS.getResult", "out", "err", "child", "codec");

        Assert.Equal(("PENDING", "token", true), (read.ParentStatus, read.ParentOwnerXid, read.Found));
        Assert.Equal(("DBOS.getResult", "out", "err", "child", "codec"),
            (read.FunctionName, read.Output, read.Error, read.ChildWorkflowId, read.Serialization));
    }

    [Fact]
    public void WithoutAnOperation_TheOperationsFieldsAreNull()
    {
        // A missing parent, or a parent with nothing at the function ID.
        var read = new WaitRecordRead(null, null, false);

        Assert.False(read.Found);
        Assert.Null(read.FunctionName);
        Assert.Null(read.Output);
        Assert.Null(read.Error);
        Assert.Null(read.ChildWorkflowId);
        Assert.Null(read.Serialization);
    }
}
