using System.Text.Json;
using Dbos.Transact.Database.Daos;
using Dbos.Transact.Exceptions;

namespace Dbos.Transact.Workflow.Internal;

/// <summary>
/// The record of a wait in a workflow body (issue #109): the one encoder and decoder of its operation row. A wait takes
/// the body's next function ID and records there the awaited workflow's end, under the name
/// <see cref="FunctionName" /> (as the other DBOS libraries name it) with the awaited workflow's ID as the row's
/// <c>child_workflow_id</c>; a replay returns the recorded end.
/// <para>
/// The row's shape here is provisional: the encoding is still to be settled (a refusal of a child workflow named
/// <see cref="FunctionName" />, or a versioned envelope), and only this class changes with it. Until then a workflow
/// named <see cref="FunctionName" /> that is started as a child is read as a wait on its replay, and refused.
/// </para>
/// <list type="bullet">
/// <item>A returned or failed workflow: its row's output or error as stored, with the name of the serializer that reads
/// it (the row's own, or the configured one for a row stored without one, frozen at the wait).</item>
/// <item>Every other end (cancelled, dead-lettered, an error without a payload, a missing row): a fixed JSON object in
/// the error column, <c>{"end":…,"workflowId":…}</c>, with no serialization name (NULL); its workflowId must be the
/// row's awaited ID, the wait's target. An output or an error always
/// names the serializer that reads it, so a NULL name marks these ends, and no serializer, whatever its name, is taken
/// for one; no configured serializer reads or writes them.</item>
/// </list>
/// </summary>
internal static class RecordedWait
{
    /// <summary>The function name of a recorded wait.</summary>
    public const string FunctionName = "DBOS.getResult";

    /// <summary>The kind named in a mismatch at a recorded wait's function ID.</summary>
    public const string Kind = "a recorded wait";

    /// <summary>Whether an operation row is a recorded wait: its name, and an awaited ID.</summary>
    public static bool IsWait(string? functionName, string? childWorkflowId) =>
        childWorkflowId is not null && string.Equals(functionName, FunctionName, StringComparison.Ordinal);

    /// <summary>The operation row that records <paramref name="end" /> at the parent's function ID.</summary>
    public static StepResult Encode(string parentWorkflowId, int functionId, WaitEnd end) => end.Kind switch
    {
        WaitEndKind.Success => new StepResult(parentWorkflowId, functionId, FunctionName,
            Output: end.Payload, ChildWorkflowId: end.WorkflowId, Serialization: end.Codec),
        WaitEndKind.Error => new StepResult(parentWorkflowId, functionId, FunctionName,
            Error: end.Payload, ChildWorkflowId: end.WorkflowId, Serialization: end.Codec),
        _ => new StepResult(parentWorkflowId, functionId, FunctionName,
            Error: JsonSerializer.Serialize(new EndRecord(EndName(end.Kind), end.WorkflowId)),
            ChildWorkflowId: end.WorkflowId, Serialization: null),
    };

    /// <summary>
    /// The end recorded at <paramref name="functionId" /> of the parent, when the row there is a wait on
    /// <paramref name="targetWorkflowId" />; any other row throws <see cref="DbosUnexpectedStepException" /> naming both
    /// kinds (or both awaited IDs).
    /// </summary>
    public static WaitEnd Decode(string parentWorkflowId, int functionId, string targetWorkflowId, WaitRecordRead row)
    {
        var attempted = $"{FunctionName} ({Kind})";
        if (row.ChildWorkflowId is null)
            throw new DbosUnexpectedStepException(parentWorkflowId, functionId, attempted, $"{row.FunctionName} ({WorkflowDao.StepKind})");
        if (!IsWait(row.FunctionName, row.ChildWorkflowId))
            throw new DbosUnexpectedStepException(parentWorkflowId, functionId, attempted, $"{row.FunctionName} ({WorkflowDao.ChildStartKind})");
        if (!string.Equals(row.ChildWorkflowId, targetWorkflowId, StringComparison.Ordinal))
            throw new DbosUnexpectedStepException(parentWorkflowId, functionId,
                $"{FunctionName} ({Kind} of {targetWorkflowId})", $"{FunctionName} ({Kind} of {row.ChildWorkflowId})");

        if (row.Serialization is null)
        {
            EndRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<EndRecord>(row.Error ?? "null");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"The wait recorded at {functionId} of workflow {parentWorkflowId} has an unreadable end.", ex);
            }
            if (record is null)
                throw new InvalidOperationException($"The wait recorded at {functionId} of workflow {parentWorkflowId} has no end.");
            var kind = EndKind(record.End, parentWorkflowId, functionId);
            // The end names the workflow it ends, the one checked above: an end for no workflow or another one is
            // refused, never given as a typed end for the wrong ID.
            if (!string.Equals(record.WorkflowId, targetWorkflowId, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    $"The wait recorded at {functionId} of workflow {parentWorkflowId} has an end for another workflow: " +
                    $"{(record.WorkflowId is null ? "none" : $"'{record.WorkflowId}'")}, not '{targetWorkflowId}'.");
            return new WaitEnd(kind, targetWorkflowId);
        }
        return row.Error is not null
            ? new WaitEnd(WaitEndKind.Error, targetWorkflowId, row.Error, row.Serialization)
            : new WaitEnd(WaitEndKind.Success, targetWorkflowId, row.Output, row.Serialization);
    }

    private static string EndName(WaitEndKind kind) => kind switch
    {
        WaitEndKind.ErrorWithoutPayload => "error-without-payload",
        WaitEndKind.Cancelled => "cancelled",
        WaitEndKind.DeadLettered => "dead-lettered",
        WaitEndKind.Missing => "missing",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "An output or an error is recorded as stored."),
    };

    private static WaitEndKind EndKind(string? name, string parentWorkflowId, int functionId) => name switch
    {
        "error-without-payload" => WaitEndKind.ErrorWithoutPayload,
        "cancelled" => WaitEndKind.Cancelled,
        "dead-lettered" => WaitEndKind.DeadLettered,
        "missing" => WaitEndKind.Missing,
        _ => throw new InvalidOperationException(
            $"The wait recorded at {functionId} of workflow {parentWorkflowId} has an unknown end: {name}."),
    };

    private sealed record EndRecord(
        [property: System.Text.Json.Serialization.JsonPropertyName("end")] string End,
        [property: System.Text.Json.Serialization.JsonPropertyName("workflowId")] string WorkflowId);
}
