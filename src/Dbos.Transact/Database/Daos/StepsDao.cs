using System.Data;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Database.Daos;

/// <summary>
/// Data-access methods for the <c>workflow_steps</c> table.
/// Port of Java's <c>StepsDAO</c>. Dialect-specific SQL is provided by subclasses.
/// </summary>
public abstract class StepsDao
{
    /// <summary>
    /// Within an open transaction, checks whether a step was already recorded and returns its prior result, or null
    /// when none was. A recorded result may carry neither an output nor an error: the step returned null, and its
    /// replay returns null too (as Java's <c>StepsDAO.checkStepResult</c>, which returns null for no row). A recorded
    /// operation of another name, or of another kind (a child workflow start, whatever its name), throws
    /// <see cref="Exceptions.DbosUnexpectedStepException" /> (see <see cref="ThrowIfNotTheStep" />).
    /// </summary>
    public abstract Task<StepResult?> CheckStepExecutionTxnAsync(
        IDbConnection connection,
        string workflowId,
        int functionId,
        string functionName,
        CancellationToken ct = default);

    /// <summary>
    /// Refuses a recorded operation that is not the step being replayed: a child workflow start or a recorded wait (each
    /// names another workflow; the mismatch then names both kinds) or another function name.
    /// </summary>
    protected static void ThrowIfNotTheStep(
        string workflowId, int functionId, string functionName, string? recordedName, string? recordedChildWorkflowId)
    {
        if (recordedChildWorkflowId is not null)
            throw new Exceptions.DbosUnexpectedStepException(workflowId, functionId,
                $"{functionName} ({WorkflowDao.StepKind})",
                $"{recordedName} ({(RecordedWait.IsWait(recordedName, recordedChildWorkflowId) ? RecordedWait.Kind : WorkflowDao.ChildStartKind)})");
        if (!string.Equals(functionName, recordedName, StringComparison.Ordinal))
            throw new Exceptions.DbosUnexpectedStepException(workflowId, functionId, functionName, recordedName ?? string.Empty);
    }

    /// <summary>
    /// Records a step result once (a second result for the same step is ignored). With an
    /// <paramref name="ownerXid" />, only while the workflow row holds that owner token, checked in the same statement;
    /// otherwise throws <see cref="Exceptions.DbosWorkflowOwnershipLostException" />.
    /// </summary>
    public abstract Task RecordStepResultTxnAsync(
        IDbConnection connection,
        StepResult result,
        long startTimeEpochMs,
        long endTimeEpochMs,
        string? ownerXid,
        CancellationToken ct = default);

    public abstract Task<IReadOnlyList<StepInfo>> ListWorkflowStepsAsync(
        string workflowId,
        bool loadOutput,
        int? limit,
        int? offset,
        CancellationToken ct = default);

    public abstract Task SleepAsync(string workflowId, int functionId, TimeSpan duration, CancellationToken ct = default);
}
