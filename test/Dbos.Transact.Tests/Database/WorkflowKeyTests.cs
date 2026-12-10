using Dbos.Transact.Database;

namespace Dbos.Transact.Tests.Database;

public sealed class WorkflowKeyTests
{
    [Fact]
    public void Of_TakesAMissingComponentAsEmpty()
    {
        Assert.Equal(new WorkflowKey("Run", "", ""), WorkflowKey.Of("Run", null, null));
        Assert.Equal(WorkflowKey.Of("Run", "Host", null), WorkflowKey.Of("Run", "Host", ""));
    }

    // The joined spelling of both is "A/B/C/": as keys they differ.
    [Fact]
    public void KeysWhoseJoinedNamesMeet_AreDifferent()
    {
        Assert.NotEqual(WorkflowKey.Of("A/B", "C", null), WorkflowKey.Of("A", "B/C", null));
        Assert.NotEqual(WorkflowKey.Of("A", "B", "C/"), WorkflowKey.Of("A", "B/C", null));
    }

    [Fact]
    public void Components_AreComparedExactly()
    {
        Assert.NotEqual(WorkflowKey.Of("run", "Host", null), WorkflowKey.Of("Run", "Host", null));
        Assert.NotEqual(WorkflowKey.Of("Run", "Host ", null), WorkflowKey.Of("Run", "Host", null));
    }
}
