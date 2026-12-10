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
}
