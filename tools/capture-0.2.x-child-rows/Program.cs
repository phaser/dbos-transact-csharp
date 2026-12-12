// Captures the rows that Dbos.Transact, built from an old release tag (see README.md), leaves for a parent workflow
// whose body started another workflow and was then stopped. In 0.2.x such a start is an unrelated workflow: it takes
// no function ID of the parent and records nothing in it. Two cut points:
//   after-step:  the body waited for the started workflow, ran its step (recorded at function ID 0), and was held;
//   before-step: the body waited for the started workflow and was held before its step.
// The DBOS instance is then disposed with the body held, so the parent stays PENDING, and the rows are written as JSON.
//
// Usage: CaptureChildRows <sqlite|postgres> <connection string> <after-step|before-step> <tag> <commit> <output.json>
// The database must be empty: the program migrates it and expects exactly the rows it writes.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dbos.Transact;
using Dbos.Transact.Postgres;
using Dbos.Transact.Sqlite;
using Dbos.Transact.Workflow;
using Microsoft.Data.Sqlite;
using Npgsql;

// The DBOS proxies of the internal workflow and step interfaces below.
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("DynamicProxyGenAssembly2")]

if (args.Length != 6 || args[0] is not ("sqlite" or "postgres") || args[2] is not ("after-step" or "before-step"))
{
    await Console.Error.WriteLineAsync(
        "Usage: CaptureChildRows <sqlite|postgres> <connection string> <after-step|before-step> <tag> <commit> <output.json>");
    return 2;
}
var (dialect, connectionString, cut, tag, commit, output) = (args[0], args[1], args[2], args[3], args[4], args[5]);
const string Schema = "dbos";
const string ExecutorId = "capture-0.2.x";

// MinVer's version of the tag (its AssemblyVersion holds only the major).
var assemblyVersion = typeof(Dbos.Transact.Dbos).Assembly
    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
    .Single().InformationalVersion;
if (!assemblyVersion.StartsWith("0.2.", StringComparison.Ordinal))
{
    await Console.Error.WriteLineAsync($"Built against Dbos.Transact {assemblyVersion}, not a 0.2.x release.");
    return 1;
}

var builder = Dbos.Transact.Dbos.Builder("capture-0-2-x").WithOptions(o => o with { ExecutorId = ExecutorId });
builder = dialect == "postgres" ? builder.UsePostgres(connectionString, Schema) : builder.UseSqlite(connectionString);
var dbos = builder.Build();
var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var steps = dbos.RegisterProxy<ICaptureSteps>(new CaptureSteps());
dbos.RegisterProxy<ICaptureChild>(new CaptureChild());
dbos.RegisterProxy<ICaptureParent>(new CaptureParent(dbos, steps, cut == "after-step", held));
await dbos.LaunchAsync();
var parent = await dbos.StartWorkflowAsync<string>("parent", "child-test-parent", null, [1]);
await held.Task.WaitAsync(TimeSpan.FromSeconds(60));
await dbos.DisposeAsync();

DbConnection connection = dialect == "postgres"
    ? new NpgsqlConnection(connectionString)
    : new SqliteConnection(connectionString);
await using (connection)
{
    await connection.OpenAsync();
    var prefix = dialect == "postgres" ? $"\"{Schema}\"." : string.Empty;
    var statusRows = await ReadRowsAsync(connection, $"SELECT * FROM {prefix}workflow_status ORDER BY created_at, workflow_uuid");
    var operationRows = await ReadRowsAsync(connection, $"SELECT * FROM {prefix}operation_outputs ORDER BY workflow_uuid, function_id");
    var children = statusRows.Where(r => (string?)r["workflow_uuid"] != parent.WorkflowId).ToList();
    if (statusRows.Count != 2 || children.Count != 1 || operationRows.Any(r => (string?)r["workflow_uuid"] != parent.WorkflowId))
    {
        await Console.Error.WriteLineAsync("The database was not empty, or the run wrote other rows than expected.");
        return 1;
    }

    var capture = new Dictionary<string, object?>
    {
        ["capturedWith"] = $"Dbos.Transact built from tag {tag} (commit {commit}), informational version {assemblyVersion}",
        ["tag"] = tag,
        ["commit"] = commit,
        ["dialect"] = dialect,
        ["cut"] = cut,
        ["parentWorkflowId"] = parent.WorkflowId,
        ["childWorkflowId"] = children[0]["workflow_uuid"],
        ["tables"] = new Dictionary<string, object?>
        {
            ["workflow_status"] = statusRows,
            ["operation_outputs"] = operationRows,
        },
    };
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(capture, new JsonSerializerOptions { WriteIndented = true }) + "\n");
}
Console.WriteLine($"Wrote {output}");
return 0;

static async Task<List<Dictionary<string, object?>>> ReadRowsAsync(DbConnection connection, string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    await using var reader = await command.ExecuteReaderAsync();
    var rows = new List<Dictionary<string, object?>>();
    while (await reader.ReadAsync())
    {
        var row = new Dictionary<string, object?>();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            row[reader.GetName(i)] = reader.GetValue(i) switch
            {
                DBNull => null,
                string s => s,
                long l => l,
                int n => (long)n,
                short n => (long)n,
                bool b => b,
                var other => throw new InvalidOperationException(
                    $"Column {reader.GetName(i)} holds a {other.GetType().Name}: {Convert.ToString(other, CultureInfo.InvariantCulture)}"),
            };
        }
        rows.Add(row);
    }
    return rows;
}

internal interface ICaptureChild
{
    Task<int> ChildAsync(int n);
}

[WorkflowClassName("child-test-children")]
internal sealed class CaptureChild : ICaptureChild
{
    [Workflow(Name = "child")]
    public Task<int> ChildAsync(int n) => Task.FromResult(n * 10);
}

internal interface ICaptureSteps
{
    [Step]
    Task<int> AddOneAsync(int value);
}

internal sealed class CaptureSteps : ICaptureSteps
{
    public Task<int> AddOneAsync(int value) => Task.FromResult(value + 1);
}

internal interface ICaptureParent
{
    Task<string> ParentAsync(int n);
}

[WorkflowClassName("child-test-parent")]
internal sealed class CaptureParent(Dbos.Transact.Dbos dbos, ICaptureSteps steps, bool runStep, TaskCompletionSource held)
    : ICaptureParent
{
    private readonly TaskCompletionSource<string> _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Workflow(Name = "parent")]
    public async Task<string> ParentAsync(int n)
    {
        var started = await dbos.StartWorkflowAsync<int>("child", "child-test-children", null, [n]);
        await started.GetResultAsync();
        if (runStep)
            await steps.AddOneAsync(n);
        held.TrySetResult();
        return await _never.Task;
    }
}
