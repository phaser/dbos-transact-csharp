namespace Dbos.Transact.Database;

/// <summary>
/// The bounds of a workflow's recovery-attempt count, which the status records carry as an <see cref="int" />. A
/// dialect stores the count saturated at <see cref="MaxStored" /> on every increment, and reads a stored count above
/// it (written before this bound, or by another runtime) as <see cref="MaxStored" />. Every
/// <c>MaxRecoveryAttempts</c> a workflow may set (at most <see cref="MaxSettableLimit" />) is exhausted at or below
/// <see cref="MaxStored" />, so a saturated count still dead-letters the workflow.
/// </summary>
public static class RecoveryAttemptCount
{
    /// <summary>The largest count stored or read: <see cref="int.MaxValue" />.</summary>
    public const int MaxStored = int.MaxValue;

    /// <summary>
    /// The largest <c>MaxRecoveryAttempts</c> a workflow may set: 2,147,483,645 (<see cref="int.MaxValue" /> − 2). A
    /// workflow is exhausted when its count passes <c>MaxRecoveryAttempts</c> + 1, so its first exhausted count,
    /// <c>MaxRecoveryAttempts</c> + 2, must still fit in <see cref="MaxStored" />.
    /// </summary>
    public const int MaxSettableLimit = MaxStored - 2;

    /// <summary>A stored count as the status records carry it: saturated at <see cref="MaxStored" />.</summary>
    public static int FromStored(long stored) => stored > MaxStored ? MaxStored : (int)stored;
}
