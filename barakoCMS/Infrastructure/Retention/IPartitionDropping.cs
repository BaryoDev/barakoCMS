using Marten;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// A <see cref="RetentionDeclaration"/> whose table is partitioned by time and can give up a whole
/// partition instead of deleting its rows one by one. The sweeper calls it once per pass, while it
/// holds the advisory lock and before it walks the tenants, so a drop runs only where the sweep
/// already runs.
/// </summary>
internal interface IPartitionDropping
{
    /// <summary>
    /// Drops the partitions in which every row is past retention for every tenant that can hold
    /// rows there, and says what it did. Does nothing, and says so, when the table is not partitioned
    /// or some tenant keeps its rows forever.
    /// </summary>
    /// <param name="store">The store whose connection runs the drop.</param>
    /// <param name="tenantIds">The tenants this pass visits. A window's length is read for each.</param>
    /// <param name="nowUtc">The time the pass counts retention from.</param>
    /// <param name="ct">Cancels the pass.</param>
    Task<PartitionDropResult> DropEligibleAsync(
        IDocumentStore store, IReadOnlyList<string> tenantIds, DateTimeOffset nowUtc, CancellationToken ct);
}

/// <summary>What one drop pass did.</summary>
/// <param name="Partitioned">False when the table is not partitioned or a tenant keeps rows forever: nothing was dropped and the row delete runs as it always did.</param>
/// <param name="Dropped">The partitions dropped, oldest first, by name.</param>
/// <param name="Due">The day partitions that are past the cutoff, which is what a complete pass drops. Includes the ones a tenant still needs, which are not dropped.</param>
/// <param name="Remaining">Partitions due but left for the next pass, because a pass drops at most <see cref="PartitionDropper.MaxWindowsPerPass"/>. For the log.</param>
/// <param name="LockTimedOut">True when a detach or drop did not finish within <see cref="PartitionDropper.LockTimeout"/> or <see cref="PartitionDropper.DropStatementTimeout"/>. For the log.</param>
/// <param name="Refused">True when PostgreSQL refused the detach as not allowed in the table's state, which is what a detach another session left pending does. For the log.</param>
/// <param name="LeaseLost">True when the pass stopped because this node no longer held the sweep's lock. For the log.</param>
/// <param name="UnknownNames">Children of the table that are not a day partition this code made (another name, another schema, bounds that are not one UTC day, a detach left pending) or a DEFAULT partition that is not the one Marten names. They are never dropped, and rows in them are only reached by the row delete.</param>
/// <param name="Failure">The error that ended the pass, when one did. What was dropped before it is in <paramref name="Dropped"/>. For the log.</param>
internal sealed record PartitionDropResult(
    bool Partitioned,
    IReadOnlyList<string> Dropped,
    int Due = 0,
    int Remaining = 0,
    bool LockTimedOut = false,
    bool Refused = false,
    bool LeaseLost = false,
    IReadOnlyList<string>? UnknownNames = null,
    Exception? Failure = null)
{
    public static PartitionDropResult NotEngaged { get; } = new(false, []);

    /// <summary>
    /// Whether every day partition past the cutoff was dropped and no child was left unread. Only
    /// then do the rows past retention all leave with a partition. It is computed from the counts, so
    /// a pass that stops early for any reason is short and not complete, and the row delete has to
    /// run for what the drop did not reach, because retention does not fail open.
    /// </summary>
    public bool IsComplete => Partitioned && Dropped.Count == Due && Unknown == 0;

    /// <summary>How many children the pass could not read.</summary>
    public int Unknown => UnknownNames?.Count ?? 0;
}
