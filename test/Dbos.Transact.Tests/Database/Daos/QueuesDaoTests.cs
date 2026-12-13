using Dbos.Transact.Database;
using Dbos.Transact.Json;
using Dbos.Transact.Workflow;
using Dbos.Transact.Workflow.Internal;

namespace Dbos.Transact.Tests.Database.Daos;

// The cases each dialect's QueuesDao runs (SqliteQueuesDaoTests, PostgresQueuesDaoTests).
internal static class QueuesDaoTests
{
    // An application can register many workflows. The claim matches the queue's rows against all of them, 1,024 here
    // (past SQLite's expression depth of 1,000, which one OR per workflow would hit), and takes the one row of a
    // registered workflow, registered last. Rows of workflows that are not registered stay ENQUEUED, also those that
    // share a registered workflow's name and differ in class or instance only.
    public static async Task AClaimMatchesItsRowAmong1024RegisteredWorkflows(SystemDatabase db)
    {
        var executorId = $"exec-{Guid.NewGuid():N}";
        var version = $"v-{Guid.NewGuid():N}";
        var queue = new Queue($"q-{Guid.NewGuid():N}");
        var registered = Enumerable.Range(0, 1024)
            .Select(i => new WorkflowKey($"Workflow{i}", $"Host{i % 7}", i % 2 == 0 ? string.Empty : $"instance{i}"))
            .ToList();
        async Task<string> EnqueuedAsync(WorkflowKey key)
        {
            var id = Guid.NewGuid().ToString();
            await db.InitWorkflowStatusAsync(
                new WorkflowStatusInternal(
                    WorkflowId: id, WorkflowName: key.WorkflowName, ClassName: key.ClassName,
                    InstanceName: key.InstanceName.Length == 0 ? null : key.InstanceName, QueueName: queue.Name,
                    DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null, AuthenticatedUser: null,
                    AssumedRole: null, AuthenticatedRoles: null,
                    Inputs: DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }), ExecutorId: executorId,
                    AppVersion: version, AppId: null, Timeout: null, Deadline: null, ParentWorkflowId: null,
                    Serialization: DbosJsonSerializer.SerializerName),
                maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            return id;
        }
        var last = registered[^1]; // Workflow1023, Host1, instance1023
        string[] unregistered =
        [
            await EnqueuedAsync(new WorkflowKey("Workflow1024", last.ClassName, last.InstanceName)),
            await EnqueuedAsync(last with { ClassName = "Host7" }),
            await EnqueuedAsync(last with { InstanceName = "instance1024" }),
        ];
        var eligible = await EnqueuedAsync(last);

        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            queue, executorId, version, partitionKey: null, Guid.NewGuid().ToString(), registered,
            [DbosJsonSerializer.SerializerName]);

        Assert.Equal([eligible], claimed);
        Assert.Equal(WorkflowState.Pending, (await db.GetWorkflowStatusAsync(eligible))!.Status);
        foreach (var id in unregistered)
            Assert.Equal(WorkflowState.Enqueued, (await db.GetWorkflowStatusAsync(id))!.Status);
    }

    // The claim computes a queued workflow's deadline from its timeout, from the claim's time, and stops it at the last
    // millisecond a DateTimeOffset holds (the executor reads the claimed row back into one before it runs it); a deadline
    // that the row has is kept, and a row with neither gets none.
    public static async Task AClaimStopsADeadlineAtTheLastOneADateTimeOffsetHolds(SystemDatabase db)
    {
        var executorId = $"exec-{Guid.NewGuid():N}";
        var version = $"v-{Guid.NewGuid():N}";
        var queue = new Queue($"q-{Guid.NewGuid():N}");
        var key = new WorkflowKey("Workflow", "Host", string.Empty);
        var tenMinutes = TimeSpan.FromMinutes(10);
        var given = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3_600_000);
        async Task<string> EnqueuedAsync(TimeSpan? timeout, DateTimeOffset? deadline)
        {
            var id = Guid.NewGuid().ToString();
            await db.InitWorkflowStatusAsync(
                new WorkflowStatusInternal(
                    WorkflowId: id, WorkflowName: key.WorkflowName, ClassName: key.ClassName, InstanceName: null,
                    QueueName: queue.Name, DeduplicationId: null, Priority: null, QueuePartitionKey: null, Delay: null,
                    AuthenticatedUser: null, AssumedRole: null, AuthenticatedRoles: null,
                    Inputs: DbosJsonSerializer.Instance.Serialize(new object?[] { 5 }), ExecutorId: executorId,
                    AppVersion: version, AppId: null, Timeout: timeout, Deadline: deadline, ParentWorkflowId: null,
                    Serialization: DbosJsonSerializer.SerializerName),
                maxRetries: 100, isRecoveryRequest: false, isDequeuedRequest: false);
            return id;
        }
        var longest = await EnqueuedAsync(TimeSpan.MaxValue, null);
        var tenMinutesLong = await EnqueuedAsync(tenMinutes, null);
        var withDeadline = await EnqueuedAsync(tenMinutes, given);
        var neither = await EnqueuedAsync(null, null);
        var before = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var claimed = await db.GetAndStartQueuedWorkflowsAsync(
            queue, executorId, version, partitionKey: null, Guid.NewGuid().ToString(), [key],
            [DbosJsonSerializer.SerializerName]);
        var after = DateTimeOffset.UtcNow;

        Assert.Equal(4, claimed.Count);
        var latest = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());
        Assert.Equal(latest, (await db.GetWorkflowStatusAsync(longest))!.Deadline);
        Assert.InRange((await db.GetWorkflowStatusAsync(tenMinutesLong))!.Deadline!.Value, before + tenMinutes, after + tenMinutes);
        Assert.Equal(given, (await db.GetWorkflowStatusAsync(withDeadline))!.Deadline);
        Assert.Null((await db.GetWorkflowStatusAsync(neither))!.Deadline);
    }
}
