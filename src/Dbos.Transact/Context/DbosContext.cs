using Dbos.Transact.Workflow;
using Timeout = Dbos.Transact.Workflow.Timeout;

namespace Dbos.Transact.Context;

/// <summary>
/// Holds per-workflow-execution state: current workflow ID, step counter, timeout, deadline,
/// parent info, and pending options for the next child workflow call.
/// Port of Java <c>DBOSContext</c>.
/// </summary>
public sealed class DbosContext
{
    // Pending options consumed on the next child workflow invocation.
    internal string? NextWorkflowId;
    internal Timeout? NextTimeout;
    internal DateTimeOffset? NextDeadline;

    private readonly string? _workflowId;
    private int _functionId;
    // Flow-local: the step that the current flow of the body runs, if any. Flows of one body that run at the same time
    // share this context (and its function IDs), but a step marks only its own flow, so a sibling flow outside the step
    // is not "in a step".
    private readonly AsyncLocal<int?> _stepFunctionId = new();
    private readonly WorkflowInfo? _parent;
    private readonly TimeSpan? _timeout;
    private readonly DateTimeOffset? _deadline;
    private SerializationStrategy _serialization;

    /// <summary>Creates an empty (outside-workflow) context.</summary>
    public DbosContext()
    {
        _workflowId = null;
        _functionId = -1;
        _parent = null;
        _timeout = null;
        _deadline = null;
        _serialization = SerializationStrategy.Default;
    }

    public DbosContext(string workflowId, WorkflowInfo? parent, TimeSpan? timeout, DateTimeOffset? deadline)
        : this(workflowId, parent, timeout, deadline, null) { }

    public DbosContext(
        string workflowId,
        WorkflowInfo? parent,
        TimeSpan? timeout,
        DateTimeOffset? deadline,
        SerializationStrategy? serialization)
    {
        _workflowId = workflowId;
        _functionId = 0;
        _parent = parent;
        _timeout = timeout;
        _deadline = deadline;
        _serialization = serialization ?? SerializationStrategy.Default;
    }

    /// <summary>Creates a copy of <paramref name="other"/>, optionally overriding the function ID.</summary>
    public DbosContext(DbosContext other, int? functionId = null)
    {
        NextWorkflowId = other.NextWorkflowId;
        NextTimeout = other.NextTimeout;
        NextDeadline = other.NextDeadline;
        _workflowId = other._workflowId;
        _functionId = functionId ?? other._functionId;
        _stepFunctionId.Value = other._stepFunctionId.Value;
        _parent = other._parent;
        _timeout = other._timeout;
        _deadline = other._deadline;
        _serialization = other._serialization;
        OwnerXid = other.OwnerXid;
        RowSerializer = other.RowSerializer;
        DeadlineEpochMs = other.DeadlineEpochMs;
        Executor = other.Executor;
    }

    /// <summary>
    /// The owner token of the execution this context belongs to. Its step results and its outcome are recorded only
    /// while the workflow row still holds it. Null outside an execution, and then nothing is checked.
    /// </summary>
    internal string? OwnerXid { get; init; }

    /// <summary>
    /// The serializer of the workflow row this execution runs: its step results are written with it, so that they
    /// read back as the row's inputs and outcome do. Null outside an execution.
    /// </summary>
    internal Json.IDbosSerializer? RowSerializer { get; init; }

    /// <summary>
    /// The deadline of the workflow row this execution runs, as its start or claim admitted it: a child started without
    /// a timeout or deadline of its own takes it. Null outside an execution or without a deadline.
    /// </summary>
    internal long? DeadlineEpochMs { get; init; }

    /// <summary>
    /// The executor that runs this execution. Only a start through that executor is a child start of it; a start through
    /// another DBOS instance from this body starts an unrelated workflow. Null outside an execution.
    /// </summary>
    internal Execution.DbosExecutor? Executor { get; init; }

    public bool IsInWorkflow => _workflowId != null;
    public bool IsInStep => _stepFunctionId.Value.HasValue;

    public string? WorkflowId => _workflowId;
    public int? StepId => _stepFunctionId.Value;
    public int CurrentFunctionId => _functionId;

    /// <summary>
    /// Takes the next function ID. Atomic: flows of one body that run at the same time (siblings started without an
    /// await in between) each take their own.
    /// </summary>
    public int GetAndIncrementFunctionId() => Interlocked.Increment(ref _functionId) - 1;

    /// <summary>
    /// Takes <paramref name="count" /> consecutive function IDs at once and returns the first: no other flow of the body
    /// takes an ID between them (a proxy call's start and wait, issue #109).
    /// </summary>
    internal int ReserveFunctionIds(int count) => Interlocked.Add(ref _functionId, count) - count;

    public void SetStepFunctionId(int functionId) => _stepFunctionId.Value = functionId;
    public void ResetStepFunctionId() => _stepFunctionId.Value = null;

    public WorkflowInfo? Parent => _parent;
    public TimeSpan? Timeout => _timeout;
    public DateTimeOffset? Deadline => _deadline;
    public SerializationStrategy Serialization => _serialization;

    public void SetSerializationStrategy(SerializationStrategy strategy) => _serialization = strategy;

    /// <summary>
    /// Consumes and returns the pending next workflow ID, then clears it.
    /// Falls back to <paramref name="fallback"/> if no pending ID is set.
    /// </summary>
    public string? ConsumeNextWorkflowId(string? fallback = null)
    {
        if (NextWorkflowId != null)
        {
            var value = NextWorkflowId;
            NextWorkflowId = null;
            return value;
        }
        return fallback;
    }

    // Static accessors delegating to the ambient context.
    public static string? GetWorkflowId() => DbosContextHolder.Get()?.WorkflowId;
    public static int? GetStepId() => DbosContextHolder.Get()?.StepId;
    public static bool InWorkflow() => DbosContextHolder.Get()?.IsInWorkflow ?? false;
    public static bool InStep() => DbosContextHolder.Get()?.IsInStep ?? false;
    public static SerializationStrategy? GetSerializationStrategy() => DbosContextHolder.Get()?.Serialization;
}
