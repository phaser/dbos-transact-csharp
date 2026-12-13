# dbos-transact-csharp

A C#/.NET port of [dbos-transact-java](https://github.com/dbos-inc/dbos-transact-java) — a lightweight durable-workflow library built on top of a relational database.

> **Status:** alpha (`0.x`) — published to NuGet for early testing. The API closely mirrors the Java reference implementation.

## What DBOS Transact gives you

- **Durable workflows** checkpointed to the database, with automatic resume-on-restart.
- **Durable queues** with no external broker.
- **Scheduled execution** — cron and long durable sleeps.
- **Workflow events and notifications** with exactly-once delivery.
- **Async workflow handles** with status polling and result retrieval.
- **Admin HTTP endpoints** and **conductor (WebSocket) protocol** parity with the other DBOS runtimes.

## Quick Start

### Install

```bash
dotnet add package Dbos.Transact --version 0.2.4
dotnet add package Dbos.Transact.Postgres --version 0.2.4
```

Or use SQLite for a zero-dependency local setup:

```bash
dotnet add package Dbos.Transact --version 0.2.4
dotnet add package Dbos.Transact.Sqlite --version 0.2.4
```

### Declare steps and a workflow

```csharp
using Dbos.Transact.Workflow;

// Steps — durable, checkpointed on each call
public interface IMySteps
{
    [Step] Task<string> FetchDataAsync(string url);
    [Step] Task SaveResultAsync(string data);
}

public sealed class MySteps : IMySteps
{
    public async Task<string> FetchDataAsync(string url) { /* ... */ }
    public async Task SaveResultAsync(string data) { /* ... */ }
}

// Workflow — resumes from the last completed step after a crash
public interface IMyWorkflow
{
    Task RunAsync(string url);
}

public sealed class MyWorkflow(IMySteps steps) : IMyWorkflow
{
    [Workflow]
    public async Task RunAsync(string url)
    {
        var data = await steps.FetchDataAsync(url);
        await steps.SaveResultAsync(data);
    }
}
```

### Register, launch, and run

```csharp
using Dbos.Transact;
using Dbos.Transact.Sqlite;

await using var dbos = Dbos.Builder("my-app")
    .UseSqlite("Data Source=myapp.db")
    .Build();

var stepProxy = dbos.RegisterProxy<IMySteps>(new MySteps());
dbos.RegisterProxy<IMyWorkflow>(new MyWorkflow(stepProxy));

await dbos.LaunchAsync();

var handle = await dbos.StartWorkflowAsync<object?>(
    workflowName: nameof(MyWorkflow.RunAsync),
    className: typeof(MyWorkflow).FullName,
    instanceName: null,
    args: ["https://example.com"]);

await handle.GetResultAsync();
```

With `Microsoft.Extensions.Hosting`:

```csharp
services.AddDbos("my-app", builder => builder.UsePostgres(connectionString));
services.AddDbosWorkflow<IMySteps, MySteps>();
services.AddDbosWorkflow<IMyWorkflow, MyWorkflow>();
// Or auto-register every [Workflow]/[Step]/[Scheduled]-bearing type in an assembly:
// services.AddDbosWorkflowsFromAssembly(typeof(Program).Assembly);
```

For a full walkthrough see [`docs/raw/csharp-programming-guide.md`](docs/raw/csharp-programming-guide.md).

### Recovery after a restart

`LaunchAsync` resumes the workflows that this executor left `PENDING` when its previous process stopped.

- **A stable, unique `ExecutorId`.** Launch finds those workflows by executor ID. The default ID is random for each
  process, so with the default a restarted process recovers nothing at launch. Give each process an ID that survives
  its restarts and that no other live process uses. Two live processes with one ID are a misconfiguration: DBOS still
  lets only one execution of a workflow record its progress, and the other one stops at its next checkpoint.
- **Through a queue.** Launch runs no workflow itself. It returns each recovered workflow to its queue, or to the
  internal queue `_dbos_internal_queue` when the workflow was started directly, and the workflow runs when a queue
  service claims it, after launch returns. Every process polls the internal queue, also when `ListenQueues` names
  other queues. The claim gives the workflow an owner token in the same statement, and only the execution that holds
  that token starts it and records its progress.
- **Only what the process can run is claimed.** A queue service claims only the workflows its process has registered
  (name, class and instance, each compared on its own) and that were recorded in a serialization it reads (its own,
  `portable_json` or `csharp_stj`). Any other workflow stays `ENQUEUED`, keeps its attempts, takes no concurrency
  slot and waits for a process that can run it; it never fails for that, and nothing is written in a format other
  than its own. A claimed workflow whose inputs cannot be read in its known serialization (values that do not decode,
  do not fit the parameters, or a null for a parameter that takes none, such as an `int`) fails alone with that cause
  as its error.
- **The version rule.** Launch recovers only the workflows of its own `AppVersion`; with no `AppVersion` set, it
  recovers its workflows of every version. The admin server's `/dbos-workflow-recovery` and the Conductor recover
  every version. A queue service claims only workflows of its own version (or of none), so a workflow recovered for
  another version waits for an executor of that version.
- **The Conductor rule.** With a `ConductorKey`, launch skips its own recovery: the Conductor decides which executors
  are gone and requests their recovery. `LaunchAsync` does not start a Conductor.
- **What a checkpoint recovers.** A recovered workflow runs again from the start with the inputs recorded when it
  started. Each step whose result (output or error) was recorded returns that result without running again, a step
  that returned null included; a step that was running when the process stopped runs again, so steps run at least
  once. Each claim counts an attempt: past `MaxRecoveryAttempts` + 1 attempts (default 100) the workflow is marked
  `MAX_RECOVERY_ATTEMPTS_EXCEEDED` and keeps its queue.
  - `MaxRecoveryAttempts` is at most 2,147,483,645 (`int.MaxValue` − 2), so that the first exhausted count,
    `MaxRecoveryAttempts` + 2, is still an `int`. A larger value throws `ArgumentOutOfRangeException` when the workflow
    is registered. The stored count stops at `int.MaxValue`; a count stored as NULL counts as 0.
  - The execution that marks the workflow throws `DbosMaxRecoveryAttemptsExceededException` with the limit in
    `MaxRetries`. A caller that finds the workflow marked already (one that waits for its result, or a later start)
    gets one whose limit is unknown, because the workflow's row does not store it: `IsMaxRetriesKnown` is false and
    `MaxRetries` is -1 (`UnknownMaxRetries`).
- **The public flags take over nothing.** `DbosExecutor.StartWorkflowAsync(..., isDequeuedRequest: true)` and
  `ExecuteWorkflowByIdAsync` with either flag run a `PENDING` workflow only when it holds no owner token (a resumed
  one, say). A workflow that a claim or another start holds, or that has ended, is left as it is: no body, no attempt,
  no change of executor, and the handle waits for its result. A start that would not run the workflow takes nothing:
  with a `QueueName` the flag has no effect, and a workflow in a serialization the process does not read throws
  `DbosUnknownSerializationException` before anything is written.
- **A result in an unknown serialization.** Waiting for a workflow that finished in a serialization the caller does not
  know throws `DbosUnknownSerializationException`; the caller's serializer never decodes it in its place.
- **Serialization.** A workflow keeps the serialization recorded with it. A process whose serializer differs (a
  `csharp_stj` process running a `portable_json` workflow another runtime started) reads each checkpoint with the
  serialization recorded beside it, and writes the new step results and the outcome in the workflow's serialization.
- **Cancel.** Cancelling a workflow also takes its owner token away. An execution still running it records nothing
  more: no step result, no output, no error. A write under a token needs the workflow `PENDING` under that token.
- **Lifecycle listeners.** `DbosLaunched` runs once the instance is launched and the admin server listens, and before
  the workers start (the queue and scheduler services), so no workflow body is admitted automatically before every
  listener has returned. A listener that throws fails the launch: the listeners already told of the launch are told
  `DbosShutDown`, what the launch started is stopped, `IsLaunched` stays false, the error is rethrown, and
  `LaunchAsync` can be called again.
  - A listener must not wait for work on this instance's queues: the workers start only after it returns.
  - A listener's own starts are not undone when the launch fails. A failed launch neither cancels a listener's own
    start nor revokes its token, so that run may still finish `SUCCESS` or `ERROR` before the retry. Only a row still
    `PENDING` when recovery runs is re-enqueued, and that recovery fences the old run's later writes.
- **Known limit.** Only step results, child workflow starts and the workflow's output or error are fenced: an
  execution that has lost its workflow to a newer one cannot record them. Streams, events and messages it sends are not
  fenced yet, so a stale execution can still write those until its next step or its end.

### Child workflows (on `main`, not released)

> **Upgrade note for work begun under 0.2.x.** In 0.2.x neither a start in a body nor an awaited result took a
> function ID; now each takes one. A workflow that a 0.2.x executor started and that is still running when the new
> version recovers it therefore finds every later step of its body one function ID further (or more). Its replay
> either meets a recorded step where it now starts a child or waits (refused with `DbosUnexpectedStepException`: the
> workflow fails), or, when the old run stopped before its next step, finds nothing there and **starts a second
> child** beside the one 0.2.x started. A body that starts nothing and only awaits a result (a retrieved handle, or
> `Dbos.GetResultAsync`) can fail the same way: its wait meets the old run's next step at its ID. So before the
> upgrade, let every workflow whose body starts workflows or awaits a workflow's result finish, or cancel it. A
> version bump alone does not keep the new executors away from these rows: rows written without an application
> version are claimed by every version.

`StartWorkflowAsync` called from a workflow body (not from a step) starts a **child** of that workflow:

- **The start.** It takes the parent's next function ID N, at the call (before its first await): starts made one after
  the other take their IDs in call order, also when they run in separate flows of the body at the same time. The
  child's ID is `StartWorkflowOptions.WorkflowId`, or else `"<parentId>-<N>"`.
- **One transaction.** The child's row (with `parent_workflow_id`) and the parent's record of the start (an
  `operation_outputs` row at N with the child's workflow name and `child_workflow_id`) are written together, only
  while the parent is `PENDING` under its execution's owner token, which the transaction locks first (PostgreSQL: a
  row lock; SQLite: an immediate transaction). A parent cancelled or recovered since gets
  `DbosWorkflowOwnershipLostException`, and nothing is written. A failure before the commit leaves neither row. The
  database's entry (`WorkflowDao.StartChildWorkflowAsync`) refuses with `ArgumentException`, before any statement, a
  start without the parent execution's owner token or whose child row names another parent.
- **Replay.** A replay of the parent returns a handle on the recorded child and starts nothing. The recorded operation
  must be a child start of the same workflow name, else `DbosUnexpectedStepException`; a step replayed where a child
  start was recorded is refused the same way, and the exception names both kinds.
- **Found rows.** A child ID that a row of another registration holds (another name, class or instance), or a
  deduplication ID that another workflow holds on the queue, is refused with `DbosConflictingWorkflowException` or
  `DbosQueueDuplicatedException`. The parent records the refusal, so a replay throws it again, with its type, even if
  the other row changed or is gone since; a deduplication refusal's record also holds the refused queue name and
  deduplication ID (as the operation's output), which its replay throws whatever the replaying call passes. The row
  that kept the child's insert out is read in one statement for both keys, the child's ID first (as Java's insert,
  whose conflict target is the ID). A row that is gone when the start reads it (another transaction removed it in
  between: on PostgreSQL, where each statement reads anew) is no answer: the insert is tried again, at most 3 times in
  one transaction. Past that the race is a transient database error: the database retries run the start again, each
  in a new transaction (3 in all), and past them it throws `DbosWorkflowExecutionConflictException` and records
  nothing. Let it out of the workflow, also from a step: a parent that lets it out is not ended by it (no ERROR), and
  a step that awaits a child's handle that throws it does not retry or record it. The parent stays `PENDING` until
  the next recovery of its executor (its next launch, or a recovery request); nothing runs it before that, and the
  recovery's replay tries the slot again. The parent's in-process handle stays faulted with the exception; a new
  wait by its ID (`GetResultAsync(workflowId)`, `RetrieveWorkflow`) follows it through the recovery, and needs the
  caller's own limit (a cancellation token), as it waits for as long as no recovery happens. Each recovery that admits
  the parent counts an attempt, and past `MaxRecoveryAttempts` it is dead-lettered, so a race that keeps coming back
  cannot replay it for ever. Any other found row, also one that failed or was dead-lettered, is
  **attached**: the start records it and returns a handle, and its end (its error, or
  `DbosMaxRecoveryAttemptsExceededException`) comes when the handle is awaited. Java throws for a found dead-lettered
  row before recording; this port attaches it, so that the parent's replay is the same whatever happens to the row.
  A top-level start of a dead-lettered ID still throws, as before. An attached row keeps its own parent (or none):
  `ListWorkflowsAsync` with `ParentWorkflowId` lists only the children a parent created; its recorded operations name
  every child it started or attached.
- **A lost acknowledgement.** The owner token of the child is made before the first write and kept across the
  start's retries, so a retry after a commit whose reply was lost finds its own start and runs the child once.
- **Timeout and deadline** (as Java's `resolveTimeoutAndDeadline`): a deadline given for the call wins; else a given
  timeout (or `Timeout.None`, for neither); else the child takes the parent's stored deadline, never its timeout. A
  child started directly with a timeout is stored with the deadline its start time plus the timeout (as Java's
  `insertWorkflowStatus`), at most the last millisecond a `DateTimeOffset` holds; a queued child's claim sets its
  deadline, at most the same last millisecond. A top-level direct start still stores no deadline for its timeout. The
  stored deadline is checked when the workflow is admitted to run (past it, the workflow is cancelled instead); it
  does not interrupt a body that already runs.
- **Queued workflows: the claim's deadline (fixed, also for top-level queued workflows).** The claim stores a queued
  workflow's deadline (claim time plus its timeout) at most at the last millisecond a `DateTimeOffset` holds. Before,
  a timeout near `TimeSpan.MaxValue` stored a deadline the executor could not read back, so the claimed workflow never
  ran and stayed `PENDING`; this was so for every queued workflow, not only children.
- **The child's context.** A child's body sees no `DbosContext.Parent`, `Timeout` or `Deadline`, whether it was
  started directly, claimed from its queue or recovered; its row's `parent_workflow_id` names the parent.
- **From a step: refused.** A start from inside a step throws `InvalidOperationException` (as Java): a step can run
  more than once (its retries, a crash before its checkpoint), and each run would start one more workflow. Nothing is
  started or recorded and no function ID is taken; the step fails as with any exception of its body. **Upgrade note:**
  a step that starts a workflow must move the start into the workflow body. Only the flow that runs a step is in it: a
  start in another flow of the same body, while a step runs, is a child start.
- **Not a child.** A start outside any workflow, or through another DBOS instance than the one that runs the body, is
  unchanged: an unrelated workflow.
- **Awaiting a result in a body is recorded.** In a workflow body (not in a step), `GetResultAsync` on a handle that
  this DBOS instance issued (a start, a child start, `RetrieveWorkflow`, `ResumeWorkflowAsync`) and
  `Dbos.GetResultAsync(workflowId)` take the body's next function ID at the call (waits take their IDs in call order,
  also in one `Task.WhenAll`), wait for the awaited workflow's end in its row, and record that end at the ID: an
  operation named `DBOS.getResult` whose `child_workflow_id` is the awaited workflow (`ListWorkflowStepsAsync` lists
  it). A replay returns the recorded end, even after the awaited workflow was resumed, rewritten or deleted: its value
  (decoded and coerced to the asked type), its error (with the decoder's limits),
  `DbosAwaitedWorkflowCancelledException`, or `DbosMaxRecoveryAttemptsExceededException` (its limit unknown). The
  wait gives the durable end from the row, also for a handle whose workflow runs in this process. A replay that meets
  another operation at the wait's ID (a step, a child start, or a wait on another workflow), and a step or a start
  that meets a recorded wait, is refused with `DbosUnexpectedStepException`, which names both.
- **The wait's own parent comes first (changed).** At each read (the replay's, each poll, the read after a write) and
  just before each write, in this order: the caller's cancellation token; the parent cancelled
  (`DbosWorkflowCancelledException`) or no longer `PENDING` under its execution's owner token
  (`DbosWorkflowOwnershipLostException`); the parent's stored deadline, at which the wait cancels its parent while it
  still holds its token (`DbosWorkflowCancelledException`); only then the awaited row. None of these ends is recorded.
  Before, a wait in a body waited on after its parent was cancelled, recovered elsewhere or past its deadline. The
  record is written in one statement, only while the parent is `PENDING` under its token; a write whose reply was lost
  returns the end recorded. Each poll is one statement, once a second; the last delay before the deadline is cut to
  the time left.
- **A missing row.** A recorded wait on a handle from a child start, and the wait of a proxy call (below), throw
  `DbosNonExistentWorkflowException` (recorded) when the child's row is gone. Every other recorded wait keeps polling,
  as before: the row may come later.
- **The child's transient race.** When a child that runs in this process lets out the transient
  `DbosWorkflowExecutionConflictException` (above), a recorded wait on its handle rethrows it unrecorded while the
  child's row is still `PENDING` under the run this process admitted; the parent then stays `PENDING` for its
  recovery, whose replay waits again. A row that a newer run claimed is waited for to its end.
- **Not recorded:** a wait outside a body or in a step (unchanged); a wait on a handle of a `DbosClient` (also one on
  the same system database) or of another DBOS instance, which takes no function ID; a handle class of your own;
  a database fault that outlasts the retries. These waits work as before: the handle that a start returned while it
  runs the workflow in this process awaits that run's task, and every other handle polls the row, also for a workflow
  that runs here (a handle from `RetrieveWorkflow` or `ResumeWorkflowAsync`, for one).
- **The proxy call (changed).** A `[Workflow]` method called through its proxy in a body of the instance that
  registered it starts the workflow as a child at the next function ID N and waits for it, recorded at N+1. Both IDs
  are taken at once, so concurrent flows of the body never split them, and N+1 stays the call's even when the start is
  refused after them; a call refused before them (in a step, or of a workflow named `DBOS.getResult`) takes no ID.
  The call returns the child's durable value, coerced to the method's return type (`T` of `Task<T>` or
  `ValueTask<T>`; nothing for `void`, `Task` and `ValueTask`), or throws its error as a handle's wait does. It threw
  `NotSupportedException` before. In a step it throws `InvalidOperationException` (a step can run more than once);
  outside a body, or through another instance (also in a step), it still throws `NotSupportedException`. A
  `CancellationToken` argument of the call is the caller's only: it can end the call's start and wait, never the
  child. With more than one such parameter, the first one is the call's token. The child's inputs hold null for every
  parameter of exactly type `CancellationToken`, and its body gets `CancellationToken.None` there, also when it is
  recovered (stored inputs with null for a `CancellationToken` parameter now give `CancellationToken.None` on every
  path). A start of such a workflow with `StartWorkflowAsync`, also in a body, still throws `NotSupportedException`
  when given a token, as before, with the default serializer, which cannot write one (issue #123); a serializer of
  your own, set in the options, decides for itself. A `[Workflow]` method that returns `ValueTask` or
  `ValueTask<T>` now has its task awaited and its value recorded, in every start (before, the task object itself was
  taken as the value).
- **The name `DBOS.getResult` is reserved for the wait's record.** In a body (not a step), a child start of a
  workflow whose name is exactly `DBOS.getResult` (ordinal: other casings are other names), through
  `StartWorkflowAsync` (with or without a queue) or a proxy call, throws `InvalidOperationException` ("Workflow
  'DBOS.getResult' cannot be started as a child of workflow <parent id>: the name is reserved for the record of a
  wait. Start it outside a workflow body, or rename it.") before any function ID is taken: nothing is written and no
  body runs, and a replay meets the same refusal at the same point. A top-level workflow of that name (started outside
  a body, directly or through a queue) and a step of that name run as before. The provider API's child start
  (`WorkflowDao.StartChildWorkflowAsync`) refuses such a child row with `ArgumentException`.
- **Limits of the wait.** A `[Workflow]` method that throws before it returns its task (a body that
  is not `async`) records the reflection wrapper (`TargetInvocationException`) as its error, not the error it threw,
  as on 0.2.x: a handle's wait and a proxy call read that same recorded error, before and after a replay. A parent
  that waits for a child queued behind it, on a queue whose concurrency is 1, waits until its deadline, or for ever
  without one.
- **A wait for one's own result is refused.** In a body (the recorded scope above), a wait whose workflow ID is the
  body's own, through `Dbos.GetResultAsync(id)` or a handle's `GetResultAsync` (for one, from `RetrieveWorkflow`),
  throws `InvalidOperationException` ("Workflow <id> cannot wait for its own result: its end comes only after this
  wait.") at once: no function ID is taken and nothing is recorded, and a replay meets the same refusal at the same
  point. Before, it waited until the body's deadline, which cancelled the body, or for ever without one. A wait in a
  step is outside the recorded scope: it is neither refused nor recorded, and it does not see the body's deadline (it
  polls with the caller's token only, or awaits the run of a start in this process), so a wait in a step for its own
  result can hang, also past a deadline, until the caller's token cancels it or someone intervenes.
- **Divergences from the other DBOS libraries.** Java and TypeScript can answer a wait from the live result; this port
  answers from the row only. TypeScript leaves out of the record only its own cancellation and suspension; this port
  also leaves out database faults. Python records after the wait and does not read its record on replay; this port's
  replay reads it and checks it. At a recorded wait's ID, Java checks the operation's name only; this port also
  checks the awaited workflow.
- **`ListWorkflowsAsync` order (changed).** Rows with the same `created_at` are now ordered by workflow ID, in the
  list's direction, so the order is total: pages read with `Limit` and `Offset` over a result set that does not change
  between them repeat and skip no row. Rows added or removed between two pages still shift the offsets, and can make
  a row repeat or be skipped. Rows with different `created_at` keep their order.

Not yet (later parts of the same work): cancelling a parent does not cancel its children, and a child whose start
failed after its commit with the database gone stays `PENDING` until the next recovery of its executor. A refusal
recorded by a serializer other than the two built-in ones replays as that serializer rebuilds it.

Provider API (for a dialect outside this repository): `WorkflowDao.StartChildWorkflowAsync` (new) holds the rules,
over a `ChildStartSession` (new; it owns the connection and the transaction, commits, and on disposal rolls back what
was not committed and closes the connection) that a dialect opens in `WorkflowDao.BeginChildStartAsync` (new, virtual:
without it a child start throws `NotSupportedException`); new records `ChildStartParent` and `ChildStartResult`, and
`SystemDatabase.StartChildWorkflowAsync`. `StepsDao.CheckStepExecutionTxnAsync` must refuse a recorded child start
(`StepsDao.ThrowIfNotTheStep`, new), and a recorded wait. The recorded wait reads and writes through
`WorkflowDao.ReadWaitRecordAsync`, `ReadWaitPollAsync` and `InsertWaitRecordAsync` (new, virtual: without them a
wait in a body throws `NotSupportedException`), with the records `WaitRecordRead` and `WaitPollRead` (new).

### Provider API changed (v0.2.1)

v0.2.0 was tagged but never published to NuGet: 0.2.1 is the first package with these changes.

The system-database provider API (the abstract DAO classes a database dialect implements) changed in this release.
The two dialects in this repository implement the new members; a dialect outside it must add them:

- `WorkflowDao.GetWorkflowClaimAsync(workflowId, ct)` (new), returning the new `WorkflowClaim` record.
- `WorkflowDao.DeadLetterOwnedWorkflowAsync(workflowId, ownerXid, ct)` and
  `WorkflowDao.CancelOwnedWorkflowAsync(workflowId, ownerXid, ct)` (new).
- `WorkflowDao.RecordWorkflowOutputAsync` and `WorkflowDao.RecordWorkflowErrorAsync` take an `ownerXid`, and with one
  must write only while the row is `PENDING` under it, else throw `DbosWorkflowOwnershipLostException`.
- `WorkflowDao.CancelWorkflowsAsync` must clear the owner token (`owner_xid`) of the rows it cancels.
- `WorkflowDao.InitWorkflowStatusAsync` (same signature) must install a new owner token for the execution it admits and
  return it in the new `WorkflowInitResult.OwnerXid`. With the recovery or dequeue flag it takes an existing `PENDING`
  row only when the row holds no owner token (installing one and counting one attempt). It changes no other existing
  row: one that holds a token, or that has ended, keeps its status, token, executor and attempts, and the result does
  not execute. Its cutoff, attempts > `maxRetries` + 1, must not overflow for `int.MaxValue`, and it throws
  `DbosMaxRecoveryAttemptsExceededException` only when its own dead-letter write took.
- Every attempt count a dialect writes stops at `int.MaxValue` (`RecoveryAttemptCount.MaxStored`), and every count it
  reads is read as a 64-bit value and mapped with `RecoveryAttemptCount.FromStored` (new), so a count another writer
  stored past `int.MaxValue` reads back as `int.MaxValue`. A write that counts an attempt uses
  `RecoveryAttemptCount.IncrementedSql` (new): a NULL count counts as 0, and the cap is compared before the addition,
  so a stored 64-bit maximum does not overflow.
- `StepsDao.RecordStepResultTxnAsync` takes an `ownerXid`, with the same rule as the outcome writes.
- `StepsDao.CheckStepExecutionTxnAsync` returns `StepResult?`: null when the step was not recorded, and a result with
  neither output nor error for a step that returned null (it used to return an empty `StepResult` for both).
- `QueuesDao.GetAndStartQueuedWorkflowsAsync` takes an `ownerXid`, the registered workflows as `WorkflowKey`s (new
  record: name, class and instance) and the serializations the process reads: the claim installs the token and counts
  the attempt in the statement that takes the row, guarded by `ENQUEUED`, and, before its limit, takes only rows whose
  `name`, `class_name` and `config_name` each equal one key's (all rows when the keys are null) and whose
  `serialization` is null or one of the names (any when they are null). It matches the keys as one set (a JSON or
  array parameter), not one condition per key: a process can register more than 1,000 workflows, past SQLite's
  expression depth.
- `QueuesDao.ReenqueueForRecoveryAsync(executorIds, appVersion, recoveryQueueName, ct)` (new).

`SystemDatabase` changed with them: `GetAndStartQueuedWorkflowsAsync` takes the token, the keys and the
serializations, `CheckStepExecutionAsync` returns `StepResult?`, and `StartClaimedWorkflowAsync`,
`CancelOwnedWorkflowAsync`, `ReenqueueForRecoveryAsync` and the token-taking overloads of `RecordWorkflowOutputAsync`,
`RecordWorkflowErrorAsync` and `RecordStepResultAsync` are new. `AwaitWorkflowResultAsync` ends on
`MAX_RECOVERY_ATTEMPTS_EXCEEDED` (with the limit unknown) and refuses a serialization it does not know.

## Packages

| NuGet | Role |
|---|---|
| `Dbos.Transact` | Core — dialect-agnostic. `[Workflow]` / `[Step]` / `[Scheduled]` surface, executor, registries, portable serializer, migrations. |
| `Dbos.Transact.Postgres` | Npgsql-backed Postgres dialect. `LISTEN`/`NOTIFY`, `SKIP LOCKED`, advisory locks. |
| `Dbos.Transact.Sqlite` | Microsoft.Data.Sqlite-backed dialect. First-class production target for small single-host projects; [Litestream](https://litestream.io) is the documented backup path. |
| `Dbos.Transact.Hosting` | `Microsoft.Extensions.Hosting` integration — `services.AddDbos(…)` + `AddDbosWorkflow<TInterface, TImpl>()`. |
| `Dbos.Transact.SemanticKernel` | Microsoft Semantic Kernel bridge. `kernel.AddDbosPlugin(dbos, tools)` checkpoints every `[Step]+[KernelFunction]` tool invocation; `kernel.AddDurableChatCompletion(dbos)` checkpoints every LLM turn. Together they let an agent loop replay end-to-end without re-spending tokens or re-firing tool side effects. |
| `Dbos.Transact.Cli` | `System.CommandLine`-based CLI (`migrate`, `reset`, `workflow`). |

## Target framework

`net8.0` (current LTS). Multi-targeting `net10.0` can be added later if there is demand.

## Documentation

- **Programming guide:** [`docs/raw/csharp-programming-guide.md`](docs/raw/csharp-programming-guide.md) — workflows, steps, queues, and a Java→C# API mapping table.
- **Design document:** [`docs/raw/design.md`](docs/raw/design.md) — v1 scope, repo layout, and architecture decisions.
- **Knowledge base:** [`docs/wiki/`](docs/wiki/) — concept, entity, and summary pages. Start at [`docs/wiki/index.md`](docs/wiki/index.md).
- **Agent instructions:** [`CLAUDE.md`](CLAUDE.md) — coding conventions, test layout, and knowledge-management protocol for LLM-assisted work on this repo.

## Upstream references

- [dbos-transact-java](https://github.com/dbos-inc/dbos-transact-java) — primary reference implementation.
- [dbos-transact-py](https://github.com/dbos-inc/dbos-transact-py) — reference for the dual-dialect pattern.
- [dbos-transact-ts](https://github.com/dbos-inc/dbos-transact-ts) — reference for the public API shape.

## License

[MIT](LICENSE)
