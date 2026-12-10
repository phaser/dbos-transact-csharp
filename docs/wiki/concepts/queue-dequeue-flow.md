---
title: "Queue Dequeue Flow"
type: concept
tags: [queues, executor, serialization, port-decision, foundational]
created: 2026-04-27
updated: 2026-12-10
sources: []
confidence: high
---

# Queue Dequeue Flow

## Definition

The queue dequeue flow is the two-phase mechanism by which DBOS executes workflows submitted to a named queue. Phase 1 inserts the workflow in `ENQUEUED` state and returns immediately without running the body. Phase 2 is driven by `QueueService`: it transitions rows to `PENDING` and calls back into the executor to run the body.

## How It Works

### Phase 1 — Enqueue (StartWorkflowAsync with QueueName)

In Java's `DBOSExecutor.executeWorkflow`, when `options.queueName() != null`, the method calls `enqueueWorkflow(...)` and immediately returns a `WorkflowHandleDBPoll` — the workflow body never executes on this call path.

In C#, the equivalent guard in `DbosExecutor.StartWorkflowAsync` is:

```csharp
// After InitWorkflowStatusAsync, before ShouldExecuteOnThisExecutor check:
if (opts.QueueName is not null)
    return new WorkflowHandleDbPoll<T>(_db, _serializer, workflowId);
```

This guard must be first: `InitWorkflowStatusAsync` returns `ShouldExecuteOnThisExecutor=true` for a fresh ENQUEUED workflow (the executor "owns" it), so without the QueueName guard the body runs immediately and bypasses the queue entirely.

### Phase 2 — Dequeue (QueueService → ExecuteClaimedWorkflowAsync)

1. `QueueService.RunQueuePollerAsync` calls `ProcessPartitionAsync` on a per-queue loop. Each poll draws a fresh claim token.
2. `GetAndStartQueuedWorkflowsAsync(queue, executorId, appVersion, partition, ownerXid, workflows, serializations)` claims rows and returns their IDs. Each claimed row goes ENQUEUED → PENDING with the claim token as its `owner_xid` and one more `recovery_attempts`, in the statement that takes it, guarded by `status = ENQUEUED` (as Java's `startQueuedWorkflows`). It claims rows of the executor's `AppVersion` or of none (`LatestApplicationVersion`, as Java's QueueService), only rows of a workflow the executor registered (`DbosExecutor.RegisteredWorkflowKeys`: name, class and instance each compared on its own — a joined `name/class/instance` string is ambiguous, `"A/B"` + `"C"` meets `"A"` + `"B/C"`), and only rows recorded in a serialization it reads (`DbosExecutor.KnownSerializations`, or none). Both filters are port additions (Java has neither) and apply before the limit. SQLite matches the keys through `json_each` of one JSON parameter (an array of `[name, class, instance]` triples, compared component by component); Postgres matches them with `unnest` of three arrays. Neither builds one condition per key: SQLite's expression depth (1,000) failed the claim at 1,000 registered workflows when it built one `OR` term per key (review round 4). The claim's attempt count stops at `int.MaxValue` (`RecoveryAttemptCount`); a NULL count counts as 0, and the cap is compared before the addition, so a stored `BIGINT` maximum cannot fail the claim and its siblings (review round 5). Every executor polls `_dbos_internal_queue`, where [[concepts/workflow-recovery]] puts recovered workflows that were started directly, also when `ListenQueues` names other queues.
3. `ExecuteClaimedWorkflowAsync(id, token)` looks up the `RegisteredWorkflow` (`GetRegisteredWorkflow`, which compares the components after the `_workflowMap` lookup) and the row's serializer — a miss of either is a local gap: it throws (`DbosWorkflowFunctionNotFoundException`, `DbosUnknownSerializationException`) and writes nothing. It then fetches raw input JSON via `GetWorkflowInputsAsync`, decodes it with the serialization recorded on the row (portable inputs as an array or as the `positionalArgs` envelope of the other runtimes), and converts the values to the declared parameter types. Inputs it cannot read are a data error: `ERROR` with the cause, written in the row's serialization under the claim token (refused when the row was cancelled or claimed again since).
4. `SystemDatabase.StartClaimedWorkflowAsync` writes nothing: it admits the start only while the row is PENDING under the claim token. Past `MaxRecoveryAttempts + 1` it dead-letters the row under the token and throws. A row cancelled, finished or claimed again since the claim is left as it is.
5. The body runs under the claim token. Its step results, output and error are written with the row's serializer, only while the row is PENDING under that token.
6. Result is written to DB; `WorkflowHandleDbPoll` on the caller's handle sees `SUCCESS`.

## Key Parameters

- **`isDequeuedRequest=true`** (public `ExecuteWorkflowByIdAsync` / `StartWorkflowAsync` only; the queue service no longer uses it): takes an existing PENDING row only when it holds no owner token (a resumed one), installing a fresh token and counting an attempt. It never replaces a token (review round 3): on a claimed or running row it runs no body, counts nothing, keeps the executor, and the handle waits for that execution. On an ended row it changes nothing either, and a start that would not run what it takes writes nothing: with a `QueueName`, or for a row that does not exist yet, the flag is dropped, and a row in a serialization the executor does not read is refused before the init (review round 4). The token-bearing start stays internal.
- **`RegisterWorkflow`**: Must be called for any workflow the executor should dequeue: the claim takes only registered workflows, matched component by component (`WorkflowKey`).
- **Adaptive polling interval**: 1 s minimum, 120 s maximum; shrinks 10% on success, doubles on error; multiplied by `_speedup` (0.01× in tests).
- **Concurrency limits**: Global (`Concurrency`) and per-worker (`WorkerConcurrency`) caps on PENDING rows; whichever is more restrictive applies.

## When To Use

This pattern applies whenever any code in the executor calls `StartWorkflowAsync` with a non-null `QueueName`. The caller receives a `WorkflowHandleDbPoll` that polls the DB for completion; the queue service drives actual execution.

## Risks & Pitfalls

### object?[] Serialization Round-Trip

Workflow args are serialized as `object?[]` via `DbosJsonSerializer`. STJ deserializes `object[]` elements as `JsonElement` rather than the original CLR types, causing `MethodInfo.Invoke` to throw `ArgumentException: Object of type 'JsonElement' cannot be converted to 'Int32'`.

**Fix**: `DbosJsonSerializer.Serialize(object?[])` wraps each element in its own `TypeEnvelope`, and `Deserialize` decodes per-element envelopes when the outer type is `object[]`:

```json
// object?[] { 5, "hello" }  →  per-element envelopes:
{"t":"System.Object[], ...","v":[
  {"t":"System.Int32, ...","v":5},
  {"t":"System.String, ...","v":"hello"}
]}
```

### Missing RegisterWorkflow

A workflow not registered on an executor is not claimed by its queue service: the row stays ENQUEUED, takes no concurrency slot, and waits for an executor that registered it. It never becomes `ERROR` for that (round 1 of the launch-recovery fix did mark it `ERROR`, which let a versionless launch fail rows of other deployments; review round 2 reverted that). A row recorded in a serialization the executor does not know is the same kind of local gap (review round 3 reversed round 2, which made it a data error): it waits, ENQUEUED with its attempts, and nothing is written in another format. Inputs a claimer cannot read in a known serialization (values that do not decode — any exception from the serializer — or do not match the declared parameters, a null for a non-nullable value parameter, named arguments) are a data error: `DbosWorkflowInputsException` recorded as that workflow's `ERROR`, under the claim token, and the queue service continues with the other IDs. Before the launch-recovery fix these cases left the workflow stuck in PENDING.

### DB Locking Strategy Differences

| Backend | Isolation | Lock Mode |
|---------|-----------|-----------|
| Postgres (no global concurrency) | REPEATABLE READ | `FOR UPDATE SKIP LOCKED` |
| Postgres (with global concurrency) | REPEATABLE READ | `FOR UPDATE NOWAIT` |
| SQLite | `IsolationLevel.Serializable` = `BEGIN IMMEDIATE` | No row-level locking |

`FOR UPDATE NOWAIT` failures (concurrent claim race) are caught and return an empty list, allowing retry on the next polling interval.

## Related Concepts

- [[concepts/durable-workflow]] — The broader workflow execution model this dequeue flow implements
- [[concepts/dialect-abstraction]] — How DAO implementations differ between Postgres and SQLite
- [[concepts/postgres-feature-fallbacks]] — SKIP LOCKED is Postgres-specific; SQLite uses BEGIN IMMEDIATE

## Sources

Derived from DBOS-23 implementation (PR #43). Reference: Java `DBOSExecutor.executeWorkflow` line 1463-1481, Java `QueuesDAO.getAndStartQueuedWorkflowsAsync`. Version claim, internal queue, input decoding and owner token: launch-recovery fix (branch `fix-launch-recovery`), after Java's `QueueService` and `DBOSExecutor` (dbos-transact-java 926bc17). Claim token, claimed start and registration filter: review round 2 of that fix, after Java's `QueuesDAO.startQueuedWorkflows`, `DBOSExecutor.executeWorkflowById(workflowId, ownerXid)` and `WorkflowDAO.deadLetterWorkflows` / `cancelOwnedWorkflow`. Component-wise key match, serialization filter and the fail-closed public dequeue flag: review round 3 (the manager's rulings 1, 2 and 5). The flat key match (`json_each`), the saturated claim count and the flagged start's decision before any write: review round 4 (rulings 1, 2 and 5). The NULL-safe, compare-first claim count: review round 5.
