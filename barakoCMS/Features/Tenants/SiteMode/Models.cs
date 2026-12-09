namespace barakoCMS.Features.Tenants.SiteMode;

internal sealed class SiteModeHandleRequest
{
    /// <summary>The handle of the tenant whose site mode is read.</summary>
    public string Handle { get; set; } = string.Empty;
}

internal sealed class SetSiteModeRequest
{
    /// <summary>The handle of the tenant whose site mode is set.</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary><c>Live</c>, <c>Holding</c> or <c>Private</c>.</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>
    /// The event-sourced entry's stream version, as <c>PUT /api/contents/{id}</c> takes it. Zero
    /// sends none. A document type is guarded by the <c>If-Match</c> header instead.
    /// </summary>
    public long Version { get; set; }
}

internal sealed class SiteModeResponse
{
    public string Tenant { get; set; } = string.Empty;

    /// <summary>
    /// The <c>Mode</c> the tenant's site entry stores, or null when it has none or the tenant has no
    /// published site entry. With several published entries, the Private one if any, else the oldest.
    /// </summary>
    public string? Mode { get; set; }

    /// <summary>The site entry the mode is read from and written to, or null when the tenant has no published one.</summary>
    public Guid? EntryId { get; set; }

    /// <summary>
    /// True when the tenant has more than one published site entry. Delivery reads Private from any
    /// of them, so no one entry's mode is the tenant's, and a write is refused with 409 until one is left.
    /// </summary>
    public bool MultiplePublished { get; set; }

    /// <summary>The entry's event stream version, to echo back in <c>version</c> on an event-sourced type. Zero when there is none.</summary>
    public long Version { get; set; }
}
