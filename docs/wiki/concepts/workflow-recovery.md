---
title: "Workflow Recovery"
type: concept
tags: [core, workflows, recovery, resilience, conductor, admin, queues, port-decision, foundational]
created: 2026-05-03
updated: 2026-12-10
sources: []
confidence: high
---

# Workflow Recovery

## Definition

When a DBOS executor process crashes or is killed while a workflow is running, the workflow record stays in `PENDING`
state, owned by that executor's ID. Workflow recovery returns such workflows to their queues, so that a live executor
runs them again from their last checkpoint. It is triggered at launch (for the launching executor's own ID), by the
admin endpoint, or by the DBOS Cloud Conductor.

## How It Works

### State preserved in the database

Every workflow is written to `workflow_status` with `status = PENDING` when it starts. When it completes, the status
becomes `SUCCESS` or `ERROR`. A workflow that was running when the process died stays `PENDING` until it is recovered.

### Recovery entry points

All three use the same re-enqueue (`SystemDatabase.ReenqueueForRecoveryAsync`, port of Java's
`QueuesDAO.reenqueueForRecovery`):

1. **Launch** (`Dbos.LaunchAsync`) — without a `ConductorKey`, it recovers its own `ExecutorId`, scoped to its
   `AppVersion` (with no `AppVersion` set, every version). This happens before the queue service starts, so no
   workflow body runs during launch. With a `ConductorKey`, launch skips it: the Conductor decides which executors are
   gone. `LaunchAsync` does not start a Conductor.
2. **DBOS Cloud Conductor** (`src/Dbos.Transact/Conductor/Conductor.cs:HandleRecoveryAsync`) — a `RecoveryRequest`
   over the WebSocket names the executor IDs that went silent. Every version.
3. **Admin HTTP endpoint** (`src/Dbos.Transact/Admin/AdminServer.cs:WorkflowRecoveryAsync`) —
   `POST /dbos-workflow-recovery` with a JSON list of executor IDs. Every version, as Java's AdminServer.

The public `DbosExecutor.RecoverPendingWorkflowsAsync(executorIds)` (admin, Conductor) covers every version; an
internal overload takes the version for launch.

### What the re-enqueue does

One `UPDATE … RETURNING workflow_uuid` per dialect. It takes the `PENDING` rows of the given executor IDs (and of the
version, when one is given), sets them `ENQUEUED`, clears `started_at_epoch_ms` and `owner_xid`, keeps each row's queue
(`_dbos_internal_queue` for a workflow that was started directly), and returns their IDs. A cancelled, failed or
finished row does not match, so it is neither run nor overwritten.

The executor runs nothing here. A recovered workflow runs when a queue service claims it (`ENQUEUED → PENDING`, one
claimer wins) and starts it through `ExecuteWorkflowByIdAsync` — see [[concepts/queue-dequeue-flow]]. Every queue
service polls `_dbos_internal_queue`, also when `ListenQueues` names other queues. The body runs again from the start;
every step with a recorded result returns it without running again — the replay guarantee of
[[concepts/durable-workflow]].

### Fencing: one execution records

Each admitted start installs a fresh owner token (`owner_xid`) in `InitWorkflowStatusAsync` when the row is `PENDING`,
and the run carries it (`DbosContext.OwnerXid`). Step results and the workflow's output and error are written only
while the row still holds that token; otherwise `DbosWorkflowOwnershipLostException` is thrown and nothing is written.
A stale execution (a process thought dead, or a second process with the same `ExecutorId`) therefore stops at its next
checkpoint. In one process, executions in progress are keyed by (workflow ID, token), as Java's `ActiveExecution`, so a
workflow recovered while its stale execution still runs there starts again.

## Key Parameters

- **`executorIds`** — The executor IDs whose `PENDING` workflows are recovered, matched by the executor ID stored when
  each workflow started.
- **`ExecutorId`** (`DbosOptions`) — Launch recovers by it. The default is random per process, so with the default a
  restarted process recovers nothing at launch. Give each process an ID that survives its restarts and that no other
  live process uses.
- **`appVersion`** — Launch: its own (with none set, every version). Admin and Conductor: every version. A queue service
  claims only rows of its own version or of none, so no workflow runs on another version's code; a workflow recovered
  for another version waits, `ENQUEUED`, for an executor of that version.
- **`MaxRecoveryAttempts`** — Set on `[Workflow(MaxRecoveryAttempts = N)]`. Defaults to
  `Constants.DefaultMaxRecoveryAttempts` (100, matching Java). Each recovered or dequeued start counts an attempt; past
  N + 1 attempts the workflow is dead-lettered as `MAX_RECOVERY_ATTEMPTS_EXCEEDED` and keeps its queue. (Using
  `int.MaxValue` here overflows the DAO check — always use the constant or a reasonable integer.)

## When To Use

- Diagnose why a crashed workflow did not run again: check that the `ExecutorId` is stable, that an executor of the
  workflow's version runs a queue service, and the workflow's attempt count.
- In a self-hosted deployment, give each process a stable unique `ExecutorId`; launch recovers its own workflows. For
  an executor that will not come back, POST its ID to `/dbos-workflow-recovery` on a live executor.
- When connected to DBOS Cloud, the Conductor requests recovery.

## Risks & Pitfalls

- **Random default `ExecutorId`.** Launch recovers by executor ID, so with the default a restarted process leaves its
  previous `PENDING` workflows alone until the admin endpoint or the Conductor recovers them.
- **A row that cannot start.** When the claiming executor has no such workflow registered, or cannot read its inputs
  (they are decoded with the serialization recorded on the row, then converted to the declared parameter types), the
  queue service records that cause as the workflow's error and goes on with the others.
- **Unfenced side channels.** Only step results and the output and error are fenced. Streams, events, sends and child
  workflow starts are not, so a stale execution can still write those until its next step or its end.
- **`MaxRecoveryAttempts` overflow bug** (fixed in DBOS-25): Using `int.MaxValue` as the default caused
  `maxRetries + 1` to overflow to `int.MinValue`, dead-lettering every workflow on its first recovery attempt. Always
  default to `Constants.DefaultMaxRecoveryAttempts = 100`.
- **Step retries vs workflow recovery are distinct.** Step-level retries (`[Step(RetriesAllowed = true)]`) happen
  within a single execution attempt. Workflow recovery runs the whole workflow again after a process crash.

## Related Concepts

- [[concepts/durable-workflow]] — PENDING state and idempotent replay are the foundation that makes recovery safe
- [[concepts/queue-dequeue-flow]] — how a recovered workflow is claimed and started
- [[concepts/step-retry-policy]] — step-level retry is distinct from workflow-level crash recovery
- [[concepts/scheduler-leadership-and-cron]] — the scheduler uses advisory locks to elect a leader; if the leader
  crashes, the lock is released and another instance takes over (different mechanism, similar concern)

## Sources

Read from `src/Dbos.Transact/Dbos.cs` (`LaunchAsync`), `src/Dbos.Transact/Execution/DbosExecutor.cs`
(`RecoverPendingWorkflowsAsync`, `ExecuteWorkflowByIdAsync`), the `ReenqueueForRecoveryAsync` and step/workflow write
methods of the SQLite and Postgres DAOs, `src/Dbos.Transact/Conductor/Conductor.cs` (`HandleRecoveryAsync`) and
`src/Dbos.Transact/Admin/AdminServer.cs` (`WorkflowRecoveryAsync`); Java reference `DBOSExecutor.recoverPendingWorkflows`
and `QueuesDAO.reenqueueForRecovery` (dbos-transact-java 926bc17). Also informed by DBOS-25 port notes (log entry
2026-04-29) documenting the `MaxRecoveryAttempts` overflow bug.
