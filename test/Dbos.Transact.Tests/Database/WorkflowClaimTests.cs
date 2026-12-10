using Dbos.Transact.Database;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Database;

public sealed class WorkflowClaimTests
{
    [Fact]
    public void Constructor_SetsAllProperties()
    {
        var claim = new WorkflowClaim(
            Status: WorkflowState.Pending,
            OwnerXid: "token-1",
            RecoveryAttempts: 3,
            DeadlineEpochMs: 1_700_000_000_000L,
            Serialization: "portable_json");

        Assert.Equal(WorkflowState.Pending, claim.Status);
        Assert.Equal("token-1", claim.OwnerXid);
        Assert.Equal(3, claim.RecoveryAttempts);
        Assert.Equal(1_700_000_000_000L, claim.DeadlineEpochMs);
        Assert.Equal("portable_json", claim.Serialization);
    }

    [Fact]
    public void NullableFields_CanBeNull()
    {
        // A cancelled row has no owner token; a row recorded without a serialization or a deadline has neither.
        var claim = new WorkflowClaim(WorkflowState.Cancelled, null, 1, null, null);

        Assert.Null(claim.OwnerXid);
        Assert.Null(claim.DeadlineEpochMs);
        Assert.Null(claim.Serialization);
    }
}
