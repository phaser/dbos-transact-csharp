---
title: "Child Workflows"
type: concept
tags: [core, workflows, recovery, port-decision, dialect-postgres, dialect-sqlite, advanced]
created: 2026-12-12
updated: 2026-12-12
sources: []
confidence: medium
---

# Child Workflows

## Definition

A child workflow is a workflow started from the body of another workflow (its parent). The start is part of the
parent's durable history: the parent records it at a function ID, as it records a step, so a replay of the parent
after a crash gets the same child and does not start a second one. Part 1 (issue #107) covers the start; recorded
waits, cancel cascades and the repair of stuck children come in later parts.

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

## Key Parameters

- `StartWorkflowOptions.WorkflowId` (the child's ID), `QueueName` / `DeduplicationId` (queued child, dedup refusal),
  `Timeout` / `Deadline` (Java's `resolveTimeoutAndDeadline`: a call's deadline wins, then its timeout or
  `Timeout.None`, else the parent's deadline, never its timeout).
- Internal test seams on `SystemDatabase`: `ChildStartBeforeTransaction`, `ChildStartBeforeCommit` (after both writes),
  `ChildStartAfterCommit` (inside the retry boundary).

## When To Use

Start work from a workflow body that must happen exactly once per parent run and that the parent may wait for
(fan-out, sub-processes). Not from a step: move the start into the body.

## Risks & Pitfalls

- **0.2.x rows (DC-9).** In 0.2.x a start took no function ID, so a parent recovered by the new version has its later
  steps shifted by one. With a recorded step at the slot the start is refused (typed mismatch); without one it starts
  a second child beside the 0.2.x one. Rows written without an application version are claimed by every version, so a
  version bump alone does not protect them. `main` must not be released before a compatibility gate; tests replay rows
  captured from a 0.2.4 executor (`tools/capture-0.2.x-child-rows`).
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

## Related Concepts

- [[concepts/workflow-recovery]] — fencing and the owner token that the start's fence checks.
- [[concepts/asynclocal-vs-threadlocal]] — the ambient context and the flow-local step marker.
- [[concepts/queue-dequeue-flow]] — a queued child is claimed like any queued workflow.
- [[concepts/dialect-abstraction]] — the rules in the core, the statements in each dialect.

## Sources

- Java reference: `dbos-transact-java` `DBOSExecutor.getParent`, `recordedChild`, `WorkflowDAO.initWorkflowStatus`
  with a parent, `DBOSContext.resolveTimeoutAndDeadline`.
- Issue #107 and its pull request.
