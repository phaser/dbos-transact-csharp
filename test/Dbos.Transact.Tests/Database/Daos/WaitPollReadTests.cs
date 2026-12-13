using Dbos.Transact.Database.Daos;

namespace Dbos.Transact.Tests.Database.Daos;

public sealed class WaitPollReadTests
{
    [Fact]
    public void Constructor_SetsAllProperties()
    {
        var read = new WaitPollRead("PENDING", "token", "SUCCESS", "out", "err", "codec", "child-token");

        Assert.Equal(("PENDING", "token"), (read.ParentStatus, read.ParentOwnerXid));
        Assert.Equal(("SUCCESS", "out", "err", "codec", "child-token"),
            (read.ChildStatus, read.ChildOutput, read.ChildError, read.ChildSerialization, read.ChildOwnerXid));
    }

    [Fact]
    public void WithoutTheAwaitedRow_TheChildsFieldsAreNull()
    {
        var read = new WaitPollRead("PENDING", "token");

        Assert.Null(read.ChildStatus);
        Assert.Null(read.ChildOutput);
        Assert.Null(read.ChildError);
        Assert.Null(read.ChildSerialization);
        Assert.Null(read.ChildOwnerXid);
    }
}
