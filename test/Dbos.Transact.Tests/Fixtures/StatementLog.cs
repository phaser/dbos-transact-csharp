using System.Collections.Concurrent;

namespace Dbos.Transact.Tests.Fixtures;

/// <summary>
/// The SQL texts a system database sent, in order, for tests that count statements (DC-13: a start and a wait use
/// keyed point reads, and a fixed number of them). Filled by <see cref="StatementLogLoggerFactory" /> on PostgreSQL
/// and by <see cref="CountingSqliteConnection" /> on SQLite.
/// </summary>
public sealed class StatementLog
{
    private static readonly string[] DataKeywords = ["SELECT", "INSERT", "UPDATE", "DELETE", "WITH"];

    private readonly ConcurrentQueue<string> _texts = new();

    /// <summary>Every text sent, transaction control and PRAGMAs included.</summary>
    public IReadOnlyList<string> All => [.. _texts];

    /// <summary>
    /// The data statements: texts whose first keyword is SELECT, INSERT, UPDATE, DELETE or WITH. Transaction control
    /// (BEGIN, COMMIT, ROLLBACK, SAVEPOINT), which the two drivers send differently, and PRAGMAs are left out, so a
    /// count means the same on both dialects.
    /// </summary>
    public IReadOnlyList<string> Statements => [.. _texts.Where(IsDataStatement)];

    public void Add(string text) => _texts.Enqueue(text);

    public void Clear() => _texts.Clear();

    public static bool IsDataStatement(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        foreach (var keyword in DataKeywords)
        {
            if (trimmed.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
                && (trimmed.Length == keyword.Length || !char.IsLetterOrDigit(trimmed[keyword.Length])))
                return true;
        }
        return false;
    }
}
