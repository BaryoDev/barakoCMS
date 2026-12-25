namespace barakoCMS.Infrastructure.Caching;

/// <summary>One delivery read, noted before it loads anything.</summary>
/// <param name="TenantSlot">Where its tenant's reads are counted.</param>
/// <param name="Stamp">The last eviction before the read began.</param>
/// <param name="SharedSince">
/// Set while a read from before the tenant's last eviction is running: that eviction. This read shares
/// answers only with reads that began after the same one.
/// </param>
internal sealed record DeliveryRead(int TenantSlot, long Stamp, long? SharedSince);

/// <summary>
/// What was evicted while delivery reads were running, so a read cannot keep or pass on an answer a
/// commit has since changed.
/// </summary>
/// <remarks>
/// Both tables have a fixed size, so memory does not grow with tenants or entries. Two tags or
/// tenants in one slot only cost a cache miss, never a stale answer.
/// </remarks>
internal sealed class DeliveryEvictions
{
    private const int TagSlots = 4096;
    private const int TenantSlots = 1024;

    // Current: running reads that began after the tenant's last eviction. Older: the ones before it.
    private record struct TenantReads(long LastEviction, int Current, int Older);

    private readonly Lock _gate = new();
    private readonly long[] _tags = new long[TagSlots];
    private readonly TenantReads[] _tenants = new TenantReads[TenantSlots];
    private long _count;

    public DeliveryRead Begin(string tenantTag)
    {
        var slot = Slot(tenantTag, TenantSlots);
        lock (_gate)
        {
            ref var tenant = ref _tenants[slot];
            long? since = tenant.Older > 0 ? tenant.LastEviction : null;
            var read = new DeliveryRead(slot, _count, since);
            tenant.Current++;
            return read;
        }
    }

    public void End(DeliveryRead read)
    {
        lock (_gate)
        {
            ref var tenant = ref _tenants[read.TenantSlot];
            if (tenant.LastEviction > read.Stamp)
                tenant.Older--;
            else
                tenant.Current--;
        }
    }

    public void Mark(string tag)
    {
        // A tenant's tags all begin with its bare tag, which ends at the second colon.
        var colon = tag.StartsWith("t:", StringComparison.Ordinal) ? tag.IndexOf(':', 2) : -1;
        var tenantTag = colon < 0 ? tag : tag[..colon];
        lock (_gate)
        {
            _tags[Slot(tag, TagSlots)] = ++_count;
            ref var tenant = ref _tenants[Slot(tenantTag, TenantSlots)];
            tenant = new TenantReads(_count, 0, tenant.Older + tenant.Current);
        }
    }

    /// <summary>The first of these tags evicted since the read began, or null.</summary>
    public string? EvictedSince(IReadOnlyList<string> tags, DeliveryRead read)
    {
        lock (_gate)
        {
            foreach (var tag in tags)
            {
                if (_tags[Slot(tag, TagSlots)] > read.Stamp)
                    return tag;
            }
        }
        return null;
    }

    private static int Slot(string value, int slots) =>
        (int)((uint)value.GetHashCode(StringComparison.Ordinal) % (uint)slots);
}
