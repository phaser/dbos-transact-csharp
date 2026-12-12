---
title: "Workflow Recovery"
type: concept
tags: [core, workflows, recovery, resilience, conductor, admin, queues, port-decision, foundational]
created: 2026-05-03
updated: 2026-12-12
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
   `AppVersion` (with no `AppVersion` set, every version). This happens before the queue service starts, so recovery
   runs no workflow body itself. The `DbosLaunched` listeners run next (after the admin server, before the queue and
   scheduler services), so a listener that throws fails the launch with no body admitted automatically: the recovered
   rows stay `ENQUEUED` with their attempts, and the retried launch runs them. A workflow a listener starts itself is
   its own: a failed launch neither cancels it nor revokes its token. With a `ConductorKey`, launch skips the
   recovery: the Conductor decides which executors are gone. `LaunchAsync` does not start a Conductor.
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

The executor runs nothing here. A recovered workflow runs when a queue service claims it (`ENQUEUED → PENDING` with
the claim's owner token, one claimer wins) and starts it under that token through `ExecuteClaimedWorkflowAsync` — see
[[concepts/queue-dequeue-flow]]. Every queue
service polls `_dbos_internal_queue`, also when `ListenQueues` names other queues. The body runs again from the start;
every step with a recorded result returns it without running again — the replay guarantee of
[[concepts/durable-workflow]].

### Fencing: one execution records

Every admitted execution holds an owner token (`owner_xid`), and the run carries it (`DbosContext.OwnerXid`). A queued
or recovered workflow gets it from the queue's claim, in the statement that takes the row (as Java's
`startQueuedWorkflows`); the start that follows runs only while the row is `PENDING` under that token
(`SystemDatabase.StartClaimedWorkflowAsync`), so a claimer that paused past a recovery and a new claim starts nothing.
A direct start gets its token from `InitWorkflowStatusAsync`. The public starts with the recovery or dequeue flag
(`StartWorkflowAsync(isDequeuedRequest: true)`, `ExecuteWorkflowByIdAsync`) take a `PENDING` row only when it holds no
token (a resumed one): they never replace a token, so a stale call takes no claimed or running execution over — no
body, no attempt, executor kept. The init keeps its update only when it installed this call's token; on any other
existing row (held, `SUCCESS`, `ERROR`, `CANCELLED`, dead-lettered) it rolls back, and it throws "dead-lettered" only
when its own mark, under its token, took (review round 4). A flagged start decides before any write that it will run
what it takes: with a `QueueName`, or on a row that does not exist yet, the flags are dropped (a plain start), and an
existing row in a serialization the executor does not read is refused with `DbosUnknownSerializationException` — so a
refusal leaves no token behind and a compatible executor can take the row at once. Step results and the workflow's output and error are
written only while the row is `PENDING` under that token; otherwise `DbosWorkflowOwnershipLostException` is thrown and
nothing is written. A cancel clears the token, so a cancelled execution records nothing more, even after a resume. A
stale execution (a process thought dead, or a second process with the same `ExecutorId`) therefore stops at its next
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
  `Constants.DefaultMaxRecoveryAttempts` (100, matching Java). Each claim (and each direct recovery start) counts an
  attempt; past N + 1 attempts the workflow is dead-lettered as `MAX_RECOVERY_ATTEMPTS_EXCEEDED`, under the claim's
  token, and keeps its queue. N is at most `RecoveryAttemptCount.MaxSettableLimit` (2,147,483,645, `int.MaxValue` − 2),
  so the first exhausted count, N + 2, is still an `int`; `RegisteredWorkflow` refuses a larger N
  (`ArgumentOutOfRangeException`), whether it comes from the attribute or is set directly (review round 4). Every
  increment (both claims, both init DAOs) stops at `int.MaxValue`, and every read goes through `long` and
  `RecoveryAttemptCount.FromStored`, so a count stored past `int.MaxValue` (Postgres keeps a `BIGINT`) reads back as
  `int.MaxValue`. The increments share one expression, `RecoveryAttemptCount.IncrementedSql`: a NULL count (the column
  is nullable in both schemas) counts as 0, and the cap is compared before the addition (review round 5). With
  `LEAST(x + 1, cap)` a NULL count became the cap on Postgres (dead-lettered on its first claim) and stayed NULL on
  SQLite (never counted), and a stored `BIGINT` maximum threw 22003 on Postgres, which rolled back the whole claim,
  healthy siblings included. The dispatch that dead-letters reports N. A caller that finds the workflow dead-lettered
  already gets `DbosMaxRecoveryAttemptsExceededException` with the limit unknown (`IsMaxRetriesKnown` false,
  `MaxRetries` = `UnknownMaxRetries` = -1): the row does not store N. That holds for a caller waiting for the result
  (`AwaitWorkflowResultAsync`), where attempts − 2 (as Java's `awaitWorkflowResult`) is wrong when a recovery took a
  claim back before its start check (review round 4), and for a later start of the row (review round 5).

## When To Use

- Diagnose why a crashed workflow did not run again: check that the `ExecutorId` is stable, that an executor of the
  workflow's version runs a queue service, and the workflow's attempt count.
- In a self-hosted deployment, give each process a stable unique `ExecutorId`; launch recovers its own workflows. For
  an executor that will not come back, POST its ID to `/dbos-workflow-recovery` on a live executor.
- When connected to DBOS Cloud, the Conductor requests recovery.

## Risks & Pitfalls

- **Random default `ExecutorId`.** Launch recovers by executor ID, so with the default a restarted process leaves its
  previous `PENDING` workflows alone until the admin endpoint or the Conductor recovers them.
- **A row of a workflow not registered here.** A queue service claims only workflows its executor registered: name,
  class and instance are each compared on their own (`WorkflowKey`), because the registry's joined `name/class/instance`
  string is ambiguous (`"A/B"` + `"C"` and `"A"` + `"B/C"` meet). Any other row stays `ENQUEUED`, takes no concurrency
  slot and waits for an executor that has it — a local gap, never an `ERROR`. The dispatch and
  `GetRegisteredWorkflow` compare the components too. A versionless launch re-enqueues its rows of every version, so
  this matters there.
- **A row in a serialization this executor does not know.** Also a local gap (review round 3): the claim takes only rows
  whose `serialization` is null or one the executor reads (`DbosSerializers.KnownNames`), so such a row stays
  `ENQUEUED` with its attempts and no error; a dispatch that meets one anyway throws `DbosUnknownSerializationException`
  and writes nothing. Nothing is ever written in a format other than the row's.
- **A row whose data cannot be read.** Inputs are decoded with the serialization recorded on the row, then converted to
  the declared parameter types. When that fails (a value that does not decode — any exception the serializer throws,
  such as `csharp_stj` `{}` failing in `Type.GetType(null)` —, a value that does not fit, a null for a non-nullable
  value parameter, which reflection would pass on as 0), the workflow fails with that cause as its error, written under
  the claim's token in the row's serialization, and the others go on.
- **A step that returned null.** It records neither an output nor an error. Replay goes by the checkpoint's presence
  (`CheckStepExecutionTxnAsync` returns null for no row), so the step replays as null and does not run again (a
  pre-existing bug on main, fixed in review round 3).
- **Serialization across runtimes.** A row keeps its serialization: each checkpoint is read with the serialization
  recorded beside it (and converted to the step's declared result type), and new step results and the outcome are
  written with the row's serializer, not the executor's.
- **Unfenced side channels.** Only step results, child workflow starts (see [[concepts/child-workflows]]) and the
  output and error are fenced. Streams, events and sends are not, so a stale execution can still write those until its
  next step or its end.
- **`MaxRecoveryAttempts` overflow bug** (default fixed in DBOS-25, the compare in review round 3): `int.MaxValue`
  made `maxRetries + 1` overflow to `int.MinValue`, dead-lettering every workflow on its first recovery attempt. The
  default is `Constants.DefaultMaxRecoveryAttempts = 100`, and the three compares (`StartClaimedWorkflowAsync`, both
  init DAOs) now widen to `long`, so an explicit `int.MaxValue` no longer wraps. Since review round 4 a limit past
  2,147,483,645 is refused at registration: at `int.MaxValue` the exhausted count, `int.MaxValue` + 2, could not be
  read back into the `int` DTOs.
- **A NULL or 64-bit attempt count** (review round 5): `recovery_attempts` is nullable in both schemas, and Postgres
  keeps a `BIGINT`. `LEAST(NULL + 1, cap)` is the cap on Postgres (it ignores the NULL), so such a row was dead-lettered
  on its first claim; SQLite's `MIN(NULL + 1, cap)` is NULL, so the row was never counted. A stored `BIGINT` maximum
  made Postgres throw 22003 on `+ 1` before `LEAST`, which rolled back every claim of the poll. An attempt count is
  therefore written with `RecoveryAttemptCount.IncrementedSql`: NULL counts as 0, and the cap is compared before
  anything is added.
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
and `QueuesDAO.reenqueueForRecovery` (dbos-transact-java 926bc17). The claim token, the claimed start, the cancel that
clears the token and the per-row serializers come from review round 2 of the fix, after Java's
`QueuesDAO.startQueuedWorkflows`, `DBOSExecutor.executeWorkflowById(workflowId, ownerXid)` and
`WorkflowDAO.cancelOwnedWorkflow`. Review round 3 added the component-wise and serialization claim filters, the
fail-closed public flags, the null step replay (Java's `StepsDAO.checkStepResult` returns null for no row), the listener
order and the terminal wait (Java's `WorkflowDAO.awaitWorkflowResult`). Review round 4 added the init's
keep-only-what-it-took rule, the flagged start's decision before any write, the limit bound with saturated counts, and
the unknown limit in the wait. Review round 5 added the NULL-safe, compare-first increment and the unknown limit on a
later start of a dead-lettered row. Also informed by DBOS-25 port notes (log entry 2026-04-29) documenting the
`MaxRecoveryAttempts` overflow bug.
