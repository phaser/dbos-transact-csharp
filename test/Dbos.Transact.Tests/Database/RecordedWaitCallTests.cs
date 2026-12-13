using Dbos.Transact.Database;
using Dbos.Transact.Json;

namespace Dbos.Transact.Tests.Database;

public sealed class RecordedWaitCallTests
{
    [Fact]
    public void Constructor_SetsAllProperties()
    {
        var live = Task.CompletedTask;

        var call = new RecordedWaitCall("parent", 3, "token", 1_700_000_000_000L, "child", DbosJsonSerializer.Instance, live, "admitted", true);

        Assert.Equal(("parent", 3, "token", 1_700_000_000_000L, "child"),
            (call.ParentWorkflowId, call.FunctionId, call.OwnerXid, call.DeadlineEpochMs, call.AwaitedWorkflowId));
        Assert.Same(DbosJsonSerializer.Instance, call.Serializer);
        Assert.Same(live, call.Live);
        Assert.Equal("admitted", call.AdmissionToken);
        Assert.True(call.MissingIsAnEnd);
    }

    [Fact]
    public void NullableFields_CanBeNull()
    {
        // A body without a token or a deadline, waiting on a handle without a live task.
        var call = new RecordedWaitCall("parent", 0, null, null, "child", DbosJsonSerializer.Instance, null, null, false);

        Assert.Null(call.OwnerXid);
        Assert.Null(call.DeadlineEpochMs);
        Assert.Null(call.Live);
        Assert.Null(call.AdmissionToken);
    }
}
