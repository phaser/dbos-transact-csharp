using System.Runtime.CompilerServices;
using Dbos.Transact.Context;
using Dbos.Transact.Execution;
using Dbos.Transact.Json;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Context;

public class DbosContextTests
{
    [Fact]
    public void DefaultCtor_NotInWorkflow()
    {
        var ctx = new DbosContext();
        Assert.False(ctx.IsInWorkflow);
        Assert.False(ctx.IsInStep);
        Assert.Null(ctx.WorkflowId);
        Assert.Null(ctx.StepId);
    }

    [Fact]
    public void WorkflowCtor_IsInWorkflow()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.True(ctx.IsInWorkflow);
        Assert.Equal("wf-1", ctx.WorkflowId);
        Assert.Equal(0, ctx.CurrentFunctionId);
    }

    [Fact]
    public void ReserveFunctionIds_TakesConsecutiveIdsAndGivesTheFirst()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.Equal(0, ctx.GetAndIncrementFunctionId());
        Assert.Equal(1, ctx.ReserveFunctionIds(2));
        Assert.Equal(3, ctx.GetAndIncrementFunctionId());
    }

    // Concurrent flows of one body each take a pair that no other flow splits (issue #109: a proxy call's start and wait).
    [Fact]
    public void ReserveFunctionIds_ConcurrentReservationsTakeDisjointPairs()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        var firsts = new System.Collections.Concurrent.ConcurrentBag<int>();
        Parallel.For(0, 1000, _ => firsts.Add(ctx.ReserveFunctionIds(2)));

        Assert.Equal(Enumerable.Range(0, 1000).Select(i => 2 * i), firsts.Order());
        Assert.Equal(2000, ctx.CurrentFunctionId);
    }

    [Fact]
    public void GetAndIncrementFunctionId_Increments()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.Equal(0, ctx.GetAndIncrementFunctionId());
        Assert.Equal(1, ctx.GetAndIncrementFunctionId());
        Assert.Equal(2, ctx.CurrentFunctionId);
    }

    // Flows of one body that run at the same time each take their own function ID: threads that reserve at once, many
    // times each, take every ID exactly once.
    [Fact]
    public void GetAndIncrementFunctionId_TakesEachIdOnceAcrossThreads()
    {
        const int threads = 4;
        const int perThread = 200_000;
        var ctx = new DbosContext("wf-1", null, null, null);
        var taken = new int[threads][];
        using var start = new Barrier(threads);
        var running = Enumerable.Range(0, threads).Select(t => new Thread(() =>
        {
            var ids = new int[perThread];
            start.SignalAndWait();
            for (var i = 0; i < perThread; i++)
                ids[i] = ctx.GetAndIncrementFunctionId();
            taken[t] = ids;
        })).ToList();
        running.ForEach(thread => thread.Start());
        running.ForEach(thread => thread.Join());

        Assert.Equal(threads * perThread, ctx.CurrentFunctionId);
        Assert.Equal(threads * perThread, taken.SelectMany(ids => ids).Distinct().Count());
    }

    [Fact]
    public void StepFunctionId_SetAndReset()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.False(ctx.IsInStep);
        ctx.SetStepFunctionId(5);
        Assert.True(ctx.IsInStep);
        Assert.Equal(5, ctx.StepId);
        ctx.ResetStepFunctionId();
        Assert.False(ctx.IsInStep);
    }

    [Fact]
    public void CopyCtor_ClonesAllFields()
    {
        var parent = new WorkflowInfo("parent-wf", 2);
        var original = new DbosContext("wf-1", parent, TimeSpan.FromSeconds(30), DateTimeOffset.UtcNow);
        original.NextWorkflowId = "pending-id";
        var copy = new DbosContext(original);

        Assert.Equal(original.WorkflowId, copy.WorkflowId);
        Assert.Equal(original.CurrentFunctionId, copy.CurrentFunctionId);
        Assert.Same(original.Parent, copy.Parent);
        Assert.Equal(original.Timeout, copy.Timeout);
        Assert.Equal(original.Deadline, copy.Deadline);
        Assert.Equal("pending-id", copy.NextWorkflowId);
    }

    // The execution's fields come along too: its owner token, its row's serializer, its stored deadline (which a child
    // started without its own takes) and its executor (only a start through it is a child start).
    [Fact]
    public void CopyCtor_ClonesTheExecutionFields()
    {
        var executor = (DbosExecutor)RuntimeHelpers.GetUninitializedObject(typeof(DbosExecutor));
        var original = new DbosContext("wf-1", null, null, null)
        {
            OwnerXid = "token",
            RowSerializer = DbosPortableSerializer.Instance,
            DeadlineEpochMs = 1_234,
            Executor = executor,
        };

        var copy = new DbosContext(original);

        Assert.Equal(("token", 1_234L), (copy.OwnerXid, copy.DeadlineEpochMs));
        Assert.Same(DbosPortableSerializer.Instance, copy.RowSerializer);
        Assert.Same(executor, copy.Executor);
    }

    [Fact]
    public void CopyCtor_OverridesFunctionId()
    {
        var original = new DbosContext("wf-1", null, null, null);
        var copy = new DbosContext(original, functionId: 7);
        Assert.Equal(7, copy.CurrentFunctionId);
    }

    [Fact]
    public void ConsumeNextWorkflowId_ClearsAfterRead()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        ctx.NextWorkflowId = "child-id";
        Assert.Equal("child-id", ctx.ConsumeNextWorkflowId());
        Assert.Null(ctx.NextWorkflowId);
        Assert.Null(ctx.ConsumeNextWorkflowId());
    }

    [Fact]
    public void ConsumeNextWorkflowId_UsesFallbackWhenNull()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.Equal("fallback", ctx.ConsumeNextWorkflowId("fallback"));
    }

    [Fact]
    public void Serialization_DefaultIsDefault()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        Assert.Equal(SerializationStrategy.Default, ctx.Serialization);
    }

    [Fact]
    public void SetSerializationStrategy_Updates()
    {
        var ctx = new DbosContext("wf-1", null, null, null);
        ctx.SetSerializationStrategy(SerializationStrategy.Portable);
        Assert.Equal(SerializationStrategy.Portable, ctx.Serialization);
    }
}
