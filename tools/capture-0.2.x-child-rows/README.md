# Capture of rows that a 0.2.x executor wrote

`Program.cs` runs a parent workflow on Dbos.Transact built from an old release tag, stops it at a cut point, and writes
the rows it left (`workflow_status`, `operation_outputs`) as JSON. The child-workflow tests read these files as data
(`test/Dbos.Transact.Tests/Fixtures/ChildWorkflows/`). They need neither this program nor the old tree. The program is
not in `Dbos.Transact.slnx`.

To capture again (SQLite shown; for PostgreSQL pass `postgres` and a connection string to an empty database):

1. `git worktree add --detach ../v0.2.4-tree v0.2.4`
2. `dotnet build tools/capture-0.2.x-child-rows -p:DbosOldTree=$PWD/../v0.2.4-tree`
3. `dotnet run --no-build --project tools/capture-0.2.x-child-rows -- sqlite "Data Source=/tmp/c.db" after-step v0.2.4 $(git rev-parse v0.2.4) test/Dbos.Transact.Tests/Fixtures/ChildWorkflows/v0.2.4-sqlite-after-step.json`

Each file's header names the tag, its commit, the dialect, the cut point and the informational version of the
Dbos.Transact assembly that wrote the rows.
