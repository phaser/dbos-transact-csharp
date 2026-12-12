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
  1. Fence: lock the parent's row (PostgreSQL `FOR NO KEY UPDATE`, the lock a step record's owner check takes; SQLite
     an immediate transaction) and check it is `PENDING` under the execution's owner token.
  2. Slot first: an operation at N must be a child start (a row with `child_workflow_id`) of the same name; it
     returns the recorded child or the recorded refusal, and nothing is inserted.
  3. Insert the child without touching a found row (PostgreSQL `ON CONFLICT DO NOTHING` without a target, which also
     covers the deduplication index; SQLite `INSERT OR IGNORE`). No row afterwards = deduplication refusal; a found
     row of another name, class or instance = conflict refusal; any other found row = attachment.
  4. Record the operation: the child's name and ID, and for a refusal the serialized refusal.
- **Owned vs attached.** Only a child the start inserted has `parent_workflow_id` = the parent; an attached row keeps
  its own parent. The parent's operations name both kinds; `ListWorkflowsAsync(ParentWorkflowId)` lists owned ones.
- **Lost acknowledgement (DC-6).** The child's owner token is made by the executor before the first write and reused
  by `DbRetryAsync`: a retry that finds its own committed start sees the child `PENDING` under its own token and runs
  it, once. A replay in a later execution has a new token and only attaches.
- **Typed replay of refusals.** Neither built-in serializer rebuilds `DbosConflictingWorkflowException` or
  `DbosQueueDuplicatedException` from a record (no message-only constructor). `ChildStartRefusals` reads the recorded
  type name (the JSON format's `type`, the portable format's `name`) and rebuilds the refusal from the recorded child
  ID, the recorded message or the call's queue fields.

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
- **SQLite blocks the caller.** Microsoft.Data.Sqlite's `BEGIN IMMEDIATE` waits for the lock in the calling thread, so
  a start (or a cancel) on a locked database returns its task only once it has the lock.
- **Divergence from Java.** Java throws for a found dead-lettered child before recording it; this port attaches it and
  gives the end at the wait, so the parent's replay is stable.
- **Recorded workflow errors lose DBOS exception types** through the JSON serializer (the wait's part, DC-4): a parent
  failed by a mismatch reports `InvalidOperationException("[type] message")` to its waiter.
- A direct start with only a timeout stores no deadline (a claim sets it for a queued one): a child given an explicit
  timeout and no queue has no deadline either, as any direct start today.

## Related Concepts

- [[concepts/workflow-recovery]] — fencing and the owner token that the start's fence checks.
- [[concepts/asynclocal-vs-threadlocal]] — the ambient context and the flow-local step marker.
- [[concepts/queue-dequeue-flow]] — a queued child is claimed like any queued workflow.
- [[concepts/dialect-abstraction]] — the rules in the core, the statements in each dialect.

## Sources

- Java reference: `dbos-transact-java` `DBOSExecutor.getParent`, `recordedChild`, `WorkflowDAO.initWorkflowStatus`
  with a parent, `DBOSContext.resolveTimeoutAndDeadline`.
- Issue #107 and its pull request.
