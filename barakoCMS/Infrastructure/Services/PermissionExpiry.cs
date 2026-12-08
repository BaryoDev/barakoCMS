using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// The cancellation sources that expire a host's cached permission decisions: one per user and one
/// for everything. Registered as a singleton, so every request scope of a host shares them and no
/// other host does.
/// </summary>
/// <remarks>
/// <see cref="CachedPermissionResolver"/> is resolved per scope while the cache it decorates is a
/// singleton, so the sources cannot live on the resolver: an invalidation on one request would
/// cancel tokens no cached entry had ever registered. They were static, which fixed that and made
/// them one set per process. A second host in the same process then expired this host's decisions
/// whenever it invalidated its own. They live in the container beside the cache they expire, held
/// outside it on purpose (see the remarks on the resolver).
///
/// A replaced source is cancelled and not disposed. A request registering a decision can still hold
/// the source an invalidation has just replaced, and reading the token of a disposed source throws,
/// which would turn a permission check during a role change into a 500. A source with no timer or
/// linked token holds nothing a dispose would release.
/// </remarks>
public sealed class PermissionExpiry
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _users = new();
    private CancellationTokenSource _everyone = new();

    /// <summary>Expiry plus the user and global tokens, to be taken before the inner read.</summary>
    internal void Register(MemoryCacheEntryOptions options, Guid userId)
    {
        options.AddExpirationToken(new CancellationChangeToken(_users.GetOrAdd(userId, _ => new CancellationTokenSource()).Token));
        options.AddExpirationToken(new CancellationChangeToken(Volatile.Read(ref _everyone).Token));
    }

    /// <summary>Evicts every decision cached for the user. The next one registers against a new source.</summary>
    internal void Expire(Guid userId)
    {
        // Cancel first, then replace, so a decision cached between the two registers against the
        // new source rather than one that has already fired and would never evict it.
        if (_users.TryRemove(userId, out var existing))
        {
            existing.Cancel();
        }
    }

    /// <summary>Evicts every cached decision of the host.</summary>
    internal void ExpireAll()
    {
        var previous = Interlocked.Exchange(ref _everyone, new CancellationTokenSource());
        previous.Cancel();

        // Per-user sources too. A global invalidation means every decision, and an entry registered
        // against both tokens is only evicted when one of them actually fires.
        foreach (var userId in _users.Keys)
        {
            if (_users.TryRemove(userId, out var token))
            {
                token.Cancel();
            }
        }
    }
}
