using System.Reflection;
using Dbos.Transact.Database;
using Dbos.Transact.Execution;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Execution;

public class RegisteredWorkflowTests
{
    private static readonly MethodInfo RunMethod =
        typeof(RegisteredWorkflowTests).GetMethod(nameof(Run), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static void Run() { }

    private static RegisteredWorkflow With(int maxRecoveryAttempts) =>
        new(nameof(Run), nameof(RegisteredWorkflowTests), InstanceName: null, Target: new object(), RunMethod,
            maxRecoveryAttempts, SerializationStrategy.Default);

    [Theory]
    [InlineData(-1)] // the default
    [InlineData(0)] // the default
    [InlineData(1)]
    [InlineData(2_147_483_645)] // RecoveryAttemptCount.MaxSettableLimit
    public void AMaxRecoveryAttemptsUpToTheBoundIsKept(int maxRecoveryAttempts)
    {
        Assert.Equal(maxRecoveryAttempts, With(maxRecoveryAttempts).MaxRecoveryAttempts);
        Assert.Equal(maxRecoveryAttempts, (With(1) with { MaxRecoveryAttempts = maxRecoveryAttempts }).MaxRecoveryAttempts);
    }

    [Theory]
    [InlineData(2_147_483_646)]
    [InlineData(int.MaxValue)]
    public void AMaxRecoveryAttemptsPastTheBoundIsRefused(int maxRecoveryAttempts)
    {
        var refused = Assert.Throws<ArgumentOutOfRangeException>(() => With(maxRecoveryAttempts));
        Assert.Equal(maxRecoveryAttempts, refused.ActualValue);
        Assert.Contains($"at most {RecoveryAttemptCount.MaxSettableLimit}", refused.Message);
        Assert.Throws<ArgumentOutOfRangeException>(() => With(1) with { MaxRecoveryAttempts = maxRecoveryAttempts });
    }
}
