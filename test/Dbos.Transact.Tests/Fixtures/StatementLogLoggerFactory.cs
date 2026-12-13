using System.Collections;
using Microsoft.Extensions.Logging;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// A logger factory for an <c>NpgsqlDataSource</c> (<c>NpgsqlDataSourceBuilder.UseLoggerFactory</c>) that adds the
/// text of every command the data source executed to a <see cref="StatementLog" />. Npgsql logs each command twice
/// under the category <c>Npgsql.Command</c>, when it starts (<c>ExecutingCommand</c>) and when it completed
/// (<c>CommandExecutionCompleted</c>, and the <c>Batch</c> forms), with its text as <c>CommandText</c>; only the
/// completed events are taken, so each execution is logged once. Only that data source's commands reach it, so tests
/// that run in parallel do not mix.
/// </summary>
public sealed class StatementLogLoggerFactory(StatementLog log) : ILoggerFactory
{
    private const string CommandCategory = "Npgsql.Command";

    public ILogger CreateLogger(string categoryName) =>
        categoryName == CommandCategory ? new CommandLogger(log) : NoLogger.Instance;

    public void AddProvider(ILoggerProvider provider) =>
        throw new NotSupportedException("A statement log takes no providers.");

    public void Dispose()
    {
    }

    private sealed class CommandLogger(StatementLog log) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name is not { } name
                || !(name.StartsWith("CommandExecutionCompleted", StringComparison.Ordinal)
                     || name.StartsWith("BatchExecutionCompleted", StringComparison.Ordinal))
                || state is not IEnumerable<KeyValuePair<string, object?>> fields)
                return;
            foreach (var (field, value) in fields)
            {
                if (field == "CommandText" && value is string text)
                    log.Add(text);
                else if (field == "BatchCommands" && value is IEnumerable commands)
                {
                    foreach (var command in commands)
                    {
                        if (CommandTextOf(command) is { } batchText)
                            log.Add(batchText);
                    }
                }
            }
        }

        // A batch's command is logged as its text, or as a (text, parameters) tuple.
        private static string? CommandTextOf(object? command) => command switch
        {
            string text => text,
            null => null,
            _ => command.GetType().GetField("Item1")?.GetValue(command) as string,
        };
    }

    private sealed class NoLogger : ILogger
    {
        public static readonly NoLogger Instance = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => false;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }
}
