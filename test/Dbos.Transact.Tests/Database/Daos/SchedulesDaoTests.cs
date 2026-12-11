using Dbos.Transact.Database;
using Dbos.Transact.Workflow;

namespace Dbos.Transact.Tests.Database.Daos;

// The cases each dialect's SchedulesDao runs (SqliteSchedulesDaoTests, PostgresSchedulesDaoTests).
internal static class SchedulesDaoTests
{
    // A caller can list schedules by many name prefixes. The list matches the names against all of them, 1,024 here
    // (past SQLite's expression depth of 1,000, which one OR per prefix would hit), and returns the one schedule that
    // the last prefix names. A name with a prefix inside it, or with a prefix that is not in the list, stays out.
    public static async Task AListMatchesTheScheduleOfTheLastOf1024Prefixes(SystemDatabase db)
    {
        var prefixes = Enumerable.Range(0, 1024).Select(i => $"p{i}-").ToList();
        await db.CreateScheduleAsync(Schedule("p1023-match"));
        await db.CreateScheduleAsync(Schedule("p1024-next"));
        await db.CreateScheduleAsync(Schedule("x-p1023-inside"));

        var listed = await db.ListSchedulesAsync(scheduleNamePrefixes: prefixes);

        Assert.Equal(["p1023-match"], Names(listed));
    }

    // "_" and "\" in a prefix are characters of the name, not LIKE's any-character wildcard or its escape.
    public static async Task APrefixMatchesAnUnderscoreAndABackslashLiterally(SystemDatabase db)
    {
        await db.CreateScheduleAsync(Schedule("a_b-1"));
        await db.CreateScheduleAsync(Schedule("axb-1"));
        await db.CreateScheduleAsync(Schedule(@"c\d-1"));
        await db.CreateScheduleAsync(Schedule("cd-1"));

        Assert.Equal(["a_b-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["a_b"])));
        Assert.Equal([@"c\d-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: [@"c\d"])));
        Assert.Equal(["a_b-1", @"c\d-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["a_b", @"c\d"])));
    }

    // A prefix matches case-sensitively on both backends (SQLite's LIKE folds ASCII case), and "%" in it is a character.
    public static async Task APrefixMatchesCaseSensitivelyAndAPercentLiterally(SystemDatabase db)
    {
        await db.CreateScheduleAsync(Schedule("Ab-1"));
        await db.CreateScheduleAsync(Schedule("ab-1"));
        await db.CreateScheduleAsync(Schedule("A%c-1"));
        await db.CreateScheduleAsync(Schedule("Axc-1"));

        Assert.Equal(["Ab-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["Ab"])));
        Assert.Equal(["ab-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["ab"])));
        Assert.Equal(["A%c-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["A%c"])));
    }

    // No prefixes is no filter, and an empty prefix matches every name.
    public static async Task NoPrefixesAndAnEmptyPrefixListEverySchedule(SystemDatabase db)
    {
        await db.CreateScheduleAsync(Schedule("a-1"));
        await db.CreateScheduleAsync(Schedule("b-1"));

        Assert.Equal(["a-1", "b-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: null)));
        Assert.Equal(["a-1", "b-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: [])));
        Assert.Equal(["a-1", "b-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: [""])));
        Assert.Equal(["a-1", "b-1"], Names(await db.ListSchedulesAsync(scheduleNamePrefixes: ["zzz", ""])));
    }

    // The prefixes and the status filter both apply: a schedule must match one prefix and have one of the statuses.
    public static async Task PrefixesAndAStatusFilterBothApply(SystemDatabase db)
    {
        await db.CreateScheduleAsync(Schedule("foo-1"));
        await db.CreateScheduleAsync(Schedule("foo-2", ScheduleStatus.Paused));
        await db.CreateScheduleAsync(Schedule("bar-1", ScheduleStatus.Paused));
        await db.CreateScheduleAsync(Schedule("baz-1"));

        var listed = await db.ListSchedulesAsync(statuses: [ScheduleStatus.Paused], scheduleNamePrefixes: ["foo-", "baz-"]);

        Assert.Equal(["foo-2"], Names(listed));
    }

    private static WorkflowSchedule Schedule(string name, ScheduleStatus status = ScheduleStatus.Active) =>
        new WorkflowSchedule(scheduleName: name, workflowName: "MyApp.Workflow", className: "MyApp", cron: "0 0 * * * *") with { Status = status };

    // The list has no order, so the names are compared sorted.
    private static List<string> Names(IReadOnlyList<WorkflowSchedule> schedules) =>
        schedules.Select(s => s.ScheduleName).Order(StringComparer.Ordinal).ToList();
}
