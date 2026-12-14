namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>What an import does with the rows of one source.</summary>
internal enum TenantImportKind
{
    /// <summary>The rows are written as stored.</summary>
    Import,

    /// <summary>The rows are not written. The policy says why.</summary>
    Skip,

    /// <summary>Rows that describe running work: written only when their state is final.</summary>
    OnlyWhenFinished,

    /// <summary>A part of the row is used, not the row.</summary>
    Apply,
}

/// <summary>
/// What an import does with one source, decided by this host and never by the archive. Declared beside the
/// source so a source added later is a decision and not a default.
/// </summary>
/// <param name="Kind">The decision.</param>
/// <param name="Note">The reason for a skip, or what a row is used for. Required for a skip.</param>
internal sealed record TenantImportPolicy(TenantImportKind Kind, string? Note = null)
{
    /// <summary>For <see cref="TenantImportKind.OnlyWhenFinished"/>: the member that holds the row's state and the stored numbers that mean it is over.</summary>
    public TenantImportFinished? Finished { get; init; }

    /// <summary>A change made to a decoded row before it is written, such as switching a schedule off. Null for a row written as stored.</summary>
    public Action<object, TenantImportAdjust>? Adjust { get; init; }

    /// <summary>A check that needs the database, made after <see cref="Adjust"/> and before the row is staged. It stops the job by throwing a stop exception.</summary>
    public Func<object, TenantImportAdjust, CancellationToken, ValueTask>? Check { get; init; }

    public static TenantImportPolicy Import() => new(TenantImportKind.Import);

    /// <summary>A row written after <paramref name="adjust"/> has changed it.</summary>
    public static TenantImportPolicy Import(Action<object, TenantImportAdjust> adjust) => new(TenantImportKind.Import) { Adjust = adjust };

    /// <summary>A row written after <paramref name="adjust"/> has changed it and <paramref name="check"/> has passed it.</summary>
    public static TenantImportPolicy Import(Action<object, TenantImportAdjust> adjust, Func<object, TenantImportAdjust, CancellationToken, ValueTask> check) =>
        new(TenantImportKind.Import) { Adjust = adjust, Check = check };

    public static TenantImportPolicy Skip(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(TenantImportKind.Skip, reason);
    }

    /// <param name="why">Why a row that is still running is left out.</param>
    /// <param name="stateMember">The property that holds the row's state, stored as a number.</param>
    /// <param name="finishedNumbers">The stored numbers that mean the work is over. Any other number is left out.</param>
    public static TenantImportPolicy OnlyWhenFinished(string why, string stateMember, params long[] finishedNumbers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateMember);
        ArgumentOutOfRangeException.ThrowIfZero(finishedNumbers.Length);
        return new(TenantImportKind.OnlyWhenFinished, why) { Finished = new TenantImportFinished(stateMember, finishedNumbers) };
    }

    public static TenantImportPolicy Apply(string what) => new(TenantImportKind.Apply, what);

    /// <summary>True when some of the rows reach the target.</summary>
    public bool WritesRows => Kind != TenantImportKind.Skip;
}

/// <summary>Where a row of running work keeps its state, and which stored numbers mean the work is over.</summary>
/// <param name="Member">The property name, matched exactly.</param>
/// <param name="Numbers">The stored numbers of the finished states. A test pins each against its enum.</param>
internal sealed record TenantImportFinished(string Member, IReadOnlyList<long> Numbers)
{
    public bool IsFinished(long stored) => Numbers.Contains(stored);
}

/// <summary>What an <see cref="TenantImportPolicy.Adjust"/> may depend on.</summary>
/// <param name="Now">The time of the write, which a schedule counts its due times from.</param>
/// <param name="EnableWorkflows">Whether the request kept the exported <c>Enabled</c> of workflows and collection syncs.</param>
/// <param name="Session">The chunk's session, for a check that reads the database. Null where a test calls an adjustment alone.</param>
/// <param name="Catalogue">The modules of this host, for a check of what a module declares. Null where a test calls an adjustment alone.</param>
/// <param name="Warnings">The job's counts, for a check that drops something and says so.</param>
internal readonly record struct TenantImportAdjust(
    DateTimeOffset Now, bool EnableWorkflows, Marten.IDocumentSession? Session = null, barakoCMS.Modules.ModuleCatalogue? Catalogue = null,
    IDictionary<string, long>? Warnings = null);
