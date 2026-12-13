---
title: "Child Workflows"
type: concept
tags: [core, workflows, recovery, port-decision, dialect-postgres, dialect-sqlite, advanced]
created: 2026-12-12
updated: 2026-12-13
sources: []
confidence: medium
---

# Child Workflows

## Definition

A child workflow is a workflow started from the body of another workflow (its parent). The start is part of the
parent's durable history: the parent records it at a function ID, as it records a step, so a replay of the parent
after a crash gets the same child and does not start a second one. A wait for a workflow's result in the body is
recorded too, so a replay gets the same end. Part 1 (issue #107) covers the start; part 2 (issue #109) the recorded
wait and the proxy call; cancel cascades and the repair of stuck children come in later parts.

## How It Works

- **Detection.** `DbosExecutor.StartWorkflowAsync` reads the ambient `DbosContext` (see
  [[concepts/asynclocal-vs-threadlocal]]). A context of this executor, in a workflow and not in a step, makes the
  start a child start. A context of another DBOS instance does not (that start stays unrelated). A start from a step
  is refused with `InvalidOperationException`, as Java's `getParent`.
- **Reservation.** The function ID N is taken at the call, before its first await, with `Interlocked.Increment`:
  flows of one body that start children at the same time each take their own. The step marker
  (`DbosContext.IsInStep`) is an `AsyncLocal` inside the shared context, so a sibling flow outside a step is not "in a
  step". The child's ID is the given one or `"<parentId>-<N>"` (Java's `"%s-%d"`).
- **One transaction** (`WorkflowDao.StartChildWorkflowAsync`, the rules once for both dialects, over a dialect's
  `ChildStartSession`):
  0. The call must carry the parent execution's owner token and a child row that names the parent
     (`ArgumentException` otherwise, before any statement).
  1. Fence: lock the parent's row (PostgreSQL `FOR NO KEY UPDATE`, the lock a step record's owner check takes; SQLite
     an immediate transaction) and check it is `PENDING` under the execution's owner token.
  2. Slot first: an operation at N must be a child start (a row with `child_workflow_id`) of the same name; it
     returns the recorded child or the recorded refusal, and nothing is inserted.
  3. Insert the child without touching a found row (PostgreSQL `ON CONFLICT DO NOTHING` without a target, which also
     covers the deduplication index; SQLite `INSERT OR IGNORE`). The insert does not say which constraint it met, so
     ONE statement (`ReadInsertConflictAsync`, one snapshot) reads both keys, the child's ID first: a found row of
     another name, class or instance = conflict refusal; another row with the ID = attachment; else a holder of the
     deduplication ID = deduplication refusal; nothing (PostgreSQL READ COMMITTED: the row was removed after the
     insert met it) = insert again, at most `ChildInsertAttempts` (3) times. Two reads would be wrong: a row with the
     child's ID that appears between them, holding the deduplication ID itself, would be taken for another holder.
     Past the attempts: `DbosWorkflowExecutionConflictException` with `IsTransient` (internal), nothing recorded. The
     database retries (`SystemDatabase.IsTransient`) run the start again in new transactions; past them the executor
     records no error for it, and the parent stays PENDING for its recovery, whose replay tries the slot again. A step
     that awaits a handle that throws it (a child's live handle, when the child itself met the race) lets it out with
     no retry and no checkpoint, also from a synchronous step body (unwrapped from `TargetInvocationException`): a
     checkpoint would replay it as a plain error after the recovery, without the flag, and end the workflow. The
     in-process handle stays faulted; a wait by ID follows the recovery (the caller sets its limit); each admitted
     recovery counts an attempt, so `MaxRecoveryAttempts` ends a race that keeps coming back.
  4. Record the operation: the child's name and ID, and for a refusal the serialized refusal (a deduplication
     refusal also records the refused queue name and deduplication ID as the operation's output, as an object array:
     the JSON serializer does not read back a `string[]`).
- **Owned vs attached.** Only a child the start inserted has `parent_workflow_id` = the parent; an attached row keeps
  its own parent. The parent's operations name both kinds; `ListWorkflowsAsync(ParentWorkflowId)` lists owned ones.
- **Lost acknowledgement (DC-6).** The child's owner token is made by the executor before the first write and reused
  by `DbRetryAsync`: a retry that finds its own committed start sees the child `PENDING` under its own token and runs
  it, once. A replay in a later execution has a new token and only attaches.
- **Typed replay of refusals.** Neither built-in serializer rebuilds `DbosConflictingWorkflowException` or
  `DbosQueueDuplicatedException` from a record (no message-only constructor). `ChildStartRefusals` reads the recorded
  type name (the JSON format's `type`, the portable format's `name`) and rebuilds the refusal from the record only:
  the child ID, the message, and the recorded queue name and deduplication ID (never the replaying call's).
- **Deadlines.** A direct child with a timeout is stored with `created_at + timeout` as its deadline (Java's
  `insertWorkflowStatus`), saturated at `DateTimeOffset.MaxValue` because a parent's stored deadline is read back into
  a `DateTimeOffset` for its children. The internal `DbosContext.DeadlineEpochMs` is filled from the admitted or
  claimed row on every path; the public `Parent`, `Timeout` and `Deadline` stay empty for a child's body on every
  path. The claim (shared by every queued workflow, in both dialects' `QueuesDao`) stops a deadline at the same
  last millisecond: an uncapped one made the claimed run fail to read its own row, and the workflow stayed PENDING.

- **Recorded wait** (part 2, `SystemDatabase.AwaitRecordedEndAsync`). A wait in a body, not in a step, on a handle
  whose issuer is the ambient context's executor (every handle the executor or `Dbos` makes carries it; a
  `DbosClient`'s has none, and database equality is not enough, since a client can wrap the same `SystemDatabase`),
  or `Dbos.GetResultAsync(id)` of that instance, takes the next function ID M synchronously at the call
  (`DbosExecutor.TryAwaitRecorded`), so waits take their IDs in call order. It records the end at M as `DBOS.getResult`
  with `child_workflow_id` = the awaited ID. Only under the parent execution's owner token: a call without one is
  refused (`ArgumentException`) before any read, and both insert DAOs refuse an empty token; the deadline's cancel is
  always under that token. Order at every read (the replay's read of M, each poll, the read of a write's winner),
  rechecked after the read returns: the caller's token; the parent's fence (CANCELLED:
  `DbosWorkflowCancelledException`; not PENDING under the body's token: `DbosWorkflowOwnershipLostException`); the
  parent's stored deadline on `Clock` (`now >= deadline`: `CancelOwnedWorkflowAsync`, true gives Cancelled, false
  reads the fence again for the cause; the caller's token is read before that cancel and after each of its two round
  trips); then the recorded or awaited row. Each insert attempt, retries included, reads the caller's token and the
  deadline first. None of these ends is recorded.
- **One statement per read.** The replay read joins the parent's row to the operation at M; each poll left-joins the
  parent's row to the awaited row (the fence is read when that row is gone); the insert is the step record's shape
  (PostgreSQL: a CTE that locks the parent `FOR NO KEY UPDATE` under the token, `ON CONFLICT DO NOTHING`; SQLite: one
  `INSERT ... SELECT ... WHERE EXISTS` with `ON CONFLICT DO NOTHING`). An insert that inserts nothing (a lost reply of
  its own write, a racer, the fence) reads M again with the fence and validates it, inside `DbRetryAsync`. A start and
  a wait send 8 statements whatever the parent's history (DC-13).
- **Delays and the live task.** Each delay is `min(AwaitPollInterval, deadline - now)` on `Clock`. A live handle's
  task wakes the wait once; after it ended the wait runs on the clock alone. Its transient fault
  (`DbosWorkflowExecutionConflictException { IsTransient: true }`) is rethrown unrecorded only while the polled row is
  PENDING under the handle's admission token (`WorkflowInitResult.OwnerXid`), judged on a poll begun after the task
  ended (a task that ended during a poll is polled again at once: that poll's snapshot may predate a newer claim); a
  row claimed by a newer attempt makes the flag stale, and the wait goes on to that attempt's end.
- **Ends** (`WaitEnd`, the one place where a row's end becomes what a wait gives; the direct wait uses it too):
  SUCCESS and ERROR as the row stores them, with the reader's serialization name frozen (the configured one for a
  legacy NULL); ERROR without a payload, CANCELLED, dead-lettered and a missing row as a fixed JSON with no
  serialization name (NULL). Since an output or an error always names its reader, NULL marks only these ends, and a
  custom serializer of any name is never taken for one (an earlier draft used the name `dbos-wait-end`, which a custom
  serializer could carry). The JSON's `workflowId` must equal the row's checked awaited ID: an end for no workflow or
  another one is refused (`InvalidOperationException`, D110-9), never given as a typed end for the wrong ID. A missing
  row ends only a recorded wait on a child start's handle and a proxy call's wait (`DbosNonExistentWorkflowException`);
  a retrieved handle and a wait by ID keep polling, as Java's `failIfMissing`.
- **Self-wait refused (the owner's choice).** `TryAwaitRecorded` refuses a wait whose target is the body's own ID
  (`InvalidOperationException`) before it takes a function ID; a replay meets the same refusal, so the IDs around it
  stay. A wait in a step is outside the recorded scope (`TryAwaitRecorded` excludes steps): it is neither refused nor
  recorded, and its fallback polls with the caller's token only or awaits the live task, never checking the body's
  deadline, so a self-wait in a step can hang, also past a finite deadline, until the caller's token cancels it or
  someone intervenes. No other DBOS library refuses it.
- **Kinds** (pair encoding, `RecordedWait`, the one encoder and decoder): a step is (any name, no child ID), a child
  start (its workflow name, a child ID), a wait (`DBOS.getResult`, a child ID). The step check, the start's replay
  and the wait's replay each refuse the other kinds with `DbosUnexpectedStepException`; the wait's replay also
  refuses a wait on another target (Java checks the name only).
- **Proxy call** (`DbosExecutor.CallChildWorkflowAsync`). `DbosContext.ReserveFunctionIds(2)` (one `Interlocked.Add`):
  the start at N, the wait at N+1. A refusal of the start after the reservation leaves both IDs spent, so N+1 stays
  the call's; the checks before it (no body or another instance, a step, an unregistered workflow, the reserved name
  `DBOS.getResult`) spend no ID. The value is coerced
  (`ArgumentCoercion`) to `T` of `Task<T>` / `ValueTask<T>`, none for `void` / `Task` / `ValueTask`. In a step:
  `InvalidOperationException`; outside a body or through another instance: `NotSupportedException`, unchanged, also
  in a step (the instance is checked first). The call's `CancellationToken` is the caller's, the first parameter of
  exactly that type (`DbosInvocationInterceptor`); every slot of exactly that type in the child's inputs is null, and
  the child's body gets `CancellationToken.None` there live (reflection's default for a null) and recovered
  (`DecodeInputs` maps a null for a `CancellationToken` parameter to None, on every path); a plain start of such a
  workflow still fails to serialize a token with the default serializer (#123; a custom serializer decides). The
  interceptor wraps a non-generic `ValueTask`, and a workflow's `ValueTask` results are unwrapped (before, the task
  object itself was taken as the value).

## Key Parameters

- `StartWorkflowOptions.WorkflowId` (the child's ID), `QueueName` / `DeduplicationId` (queued child, dedup refusal),
  `Timeout` / `Deadline` (Java's `resolveTimeoutAndDeadline`: a call's deadline wins, then its timeout or
  `Timeout.None`, else the parent's deadline, never its timeout).
- Internal test seams on `SystemDatabase`: `ChildStartBeforeTransaction`, `ChildStartBeforeCommit` (after both writes),
  `ChildStartAfterCommit` (inside the retry boundary); for the wait `WaitRecordBeforeWrite` (outside the write),
  `WaitRecordAfterWrite` (inside the retry boundary: a retryable throw plays a lost reply) and
  `WaitBeforeDeadlineCancel`.
- `SystemDatabase.Clock` (internal `TimeProvider`, `ManualClock` in tests) drives the wait's delays and deadline;
  `SystemDatabase.AwaitPollInterval` is 1 s.

## When To Use

Start work from a workflow body that must happen exactly once per parent run and that the parent may wait for
(fan-out, sub-processes). Not from a step: move the start into the body.

## Risks & Pitfalls

- **0.2.x rows (DC-9).** In 0.2.x a start took no function ID, so a parent recovered by the new version has its later
  steps shifted by one. With a recorded step at the slot the start is refused (typed mismatch); without one it starts
  a second child beside the 0.2.x one. Rows written without an application version are claimed by every version, so a
  version bump alone does not protect them. No compatibility gate (the maintainer's choice, 2026-12-13): the README's
  upgrade note asks to let such workflows finish, or cancel them, before the upgrade. Tests replay rows captured from
  a 0.2.4 executor (`tools/capture-0.2.x-child-rows`).
- **JSON serializer and `string[]`** (on main): `string[]` matches `object?[]` by array covariance, so
  `DbosJsonSerializer.Serialize` writes per-element envelopes that `Deserialize` cannot read back as a `string[]`.
- **SQLite blocks the caller.** Microsoft.Data.Sqlite's `BEGIN IMMEDIATE` waits for the lock in the calling thread, so
  a start (or a cancel) on a locked database returns its task only once it has the lock.
- **Divergence from Java.** Java throws for a found dead-lettered child before recording it; this port attaches it and
  gives the end at the wait, so the parent's replay is stable.
- **Recorded workflow errors lose DBOS exception types** through the JSON serializer (the wait's part, DC-4): a parent
  failed by a mismatch reports `InvalidOperationException("[type] message")` to its waiter.
- A top-level direct start with only a timeout stores no deadline (a claim sets it for a queued one); a direct child
  stores one (above).
- **The wait's stored form: the pair, with the name reserved (the owner's choice).** Of the two encodings weighed
  (the pair with a refusal of a child start named `DBOS.getResult`, or a versioned envelope), the pair is kept: a
  child start of a workflow named exactly `DBOS.getResult` (start, queued start, proxy call) is refused with
  `InvalidOperationException` before any function ID is taken, and `WorkflowDao.StartChildWorkflowAsync` refuses such
  a row (`ArgumentException`), so a start's record never carries the wait's name. Top-level starts, queue claims and
  steps of that name are unchanged. No other DBOS library reserves the name.
- **0.2.x rows (DC-9) also for waits.** A 0.2.x wait took no ID, so a 0.2.x workflow in flight whose body only waited
  is shifted too: drain it before the upgrade.
- **Synchronous throw.** A `[Workflow]` method that throws before it returns its task records the reflection's
  `TargetInvocationException` as its error (as on 0.2.x); the proxy call and a handle's wait read the same record. A
  fix belongs on `main` on its own, not in the proxy call.
- **Queue deadlock.** A parent that waits for a child queued behind it on a queue of concurrency 1 waits until its
  deadline, or for ever without one; the bounding policy is designed with the cancel cascade. A body that awaits its
  own ID waits for ever.
- **Divergences.** Java and TypeScript can answer a wait from the live result; this port reads the row only.
  TypeScript leaves out of the record only its own cancellation and suspension; this port also leaves out database
  faults. Python records after the wait and does not read its record on replay; this port's replay reads and checks
  it.

## Related Concepts

- [[concepts/workflow-recovery]] — fencing and the owner token that the start's fence checks.
- [[concepts/asynclocal-vs-threadlocal]] — the ambient context and the flow-local step marker.
- [[concepts/queue-dequeue-flow]] — a queued child is claimed like any queued workflow.
- [[concepts/dialect-abstraction]] — the rules in the core, the statements in each dialect.

## Sources

- Java reference: `dbos-transact-java` `DBOSExecutor.getParent`, `recordedChild`, `WorkflowDAO.initWorkflowStatus`
  with a parent, `DBOSContext.resolveTimeoutAndDeadline`; for the wait `DBOSExecutor.getResult` and
  `awaitWorkflowResult` (`failIfMissing`).
- Python reference: `dbos` `_core.py` (`WorkflowHandleFuture._get_result`, `WorkflowHandlePolling._get_result`),
  `_dbos.py` (`DBOS.get_result`).
- TypeScript reference: `dbos-transact-ts` `workflow.ts` (`InvokedHandle`, `RetrievedHandle`), `dbos-executor.ts`
  (`retrieveWorkflow`).
- Issues #107 and #109 and their pull requests.
