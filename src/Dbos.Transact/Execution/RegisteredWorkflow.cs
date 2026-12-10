using System.Reflection;
using System.Runtime.ExceptionServices;
using Dbos.Transact.Database;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Execution;

public sealed record RegisteredWorkflow(
    string WorkflowName,
    string ClassName,
    string? InstanceName,
    object Target,
    MethodInfo WorkflowMethod,
    int MaxRecoveryAttempts,
    SerializationStrategy SerializationStrategy)
{
    private readonly int _maxRecoveryAttempts = Checked(MaxRecoveryAttempts);

    /// <summary>
    /// The recovery attempts allowed before the workflow is dead-lettered; zero or less means
    /// <see cref="Constants.DefaultMaxRecoveryAttempts" />. At most <see cref="RecoveryAttemptCount.MaxSettableLimit" />
    /// (2,147,483,645); a larger value throws <see cref="ArgumentOutOfRangeException" />, whether it comes from
    /// <see cref="WorkflowAttribute.MaxRecoveryAttempts" /> or is set here.
    /// </summary>
    public int MaxRecoveryAttempts
    {
        get => _maxRecoveryAttempts;
        init => _maxRecoveryAttempts = Checked(value);
    }

    public static string FullyQualifiedName(string workflowName, string className, string? instanceName = null) =>
        $"{workflowName}/{className}/{instanceName ?? ""}";

    private static int Checked(int maxRecoveryAttempts) =>
        maxRecoveryAttempts <= RecoveryAttemptCount.MaxSettableLimit
            ? maxRecoveryAttempts
            : throw new ArgumentOutOfRangeException(nameof(maxRecoveryAttempts), maxRecoveryAttempts,
                $"MaxRecoveryAttempts may be at most {RecoveryAttemptCount.MaxSettableLimit} (int.MaxValue - 2): a workflow is dead-lettered once its attempt count passes MaxRecoveryAttempts + 1, and that count must fit in an int.");

    public string FqName => FullyQualifiedName(WorkflowName, ClassName, InstanceName);

    /// <summary>
    /// Invokes the workflow method, unwrapping <see cref="TargetInvocationException"/> to preserve
    /// the original exception's stack trace. Port of Java's <c>RegisteredWorkflow.invoke(Object[])</c>.
    /// </summary>
    public T Invoke<T>(object?[]? args)
    {
        try
        {
            return (T)WorkflowMethod.Invoke(Target, args)!;
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable — satisfies the compiler
        }
    }
}
