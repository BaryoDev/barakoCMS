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
    public static TenantImportPolicy Import() => new(TenantImportKind.Import);

    public static TenantImportPolicy Skip(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(TenantImportKind.Skip, reason);
    }

    public static TenantImportPolicy OnlyWhenFinished(string why) => new(TenantImportKind.OnlyWhenFinished, why);

    public static TenantImportPolicy Apply(string what) => new(TenantImportKind.Apply, what);

    /// <summary>True when some of the rows reach the target.</summary>
    public bool WritesRows => Kind != TenantImportKind.Skip;
}
