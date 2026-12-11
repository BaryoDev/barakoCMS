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
/// <param name="Retained">Partitions past the cutoff that were kept: a tenant in them is still inside its window, or they are among the newest windows, which are never dropped.</param>
/// <param name="Remaining">Partitions due but left for the next pass, because a pass drops at most <see cref="PartitionDropper.MaxWindowsPerPass"/>.</param>
/// <param name="LockTimedOut">True when the table stayed locked past <see cref="PartitionDropper.LockTimeout"/>. The pass stopped and the next one tries again.</param>
/// <param name="Interrupted">Partitions whose concurrent detach was cancelled and is finished by the next pass.</param>
/// <param name="LeaseLost">True when the pass stopped because this node no longer held the sweep's lock.</param>
internal sealed record PartitionDropResult(
    bool Partitioned,
    IReadOnlyList<string> Dropped,
    int Retained = 0,
    int Remaining = 0,
    bool LockTimedOut = false,
    int Interrupted = 0,
    bool LeaseLost = false)
{
    public static PartitionDropResult NotEngaged { get; } = new(false, []);

    /// <summary>
    /// Whether every partition that is past the cutoff is gone. Only then do the rows past retention
    /// all leave with a partition. A partial pass leaves some behind, and the row delete has to run
    /// for them, because retention does not fail open.
    /// </summary>
    public bool IsComplete =>
        Partitioned && Retained == 0 && Remaining == 0 && !LockTimedOut && Interrupted == 0 && !LeaseLost;
}
