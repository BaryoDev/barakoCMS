using System.Collections.Concurrent;

namespace MyBarakoService;

/// <summary>
/// Which message ids this service has handled or is handling. A message is delivered at least once,
/// so the same id can arrive twice, and two copies can arrive at the same moment.
/// </summary>
/// <remarks>
/// This one is in memory: it forgets on restart, and a second instance does not share it. That is
/// safe here because the write back carries the message id as its <c>Idempotency-Key</c>, so barakoCMS
/// answers a repeat with the first write. A service that does more than one such write replaces this
/// with a table in its own database.
/// </remarks>
public sealed class SeenMessages(TimeProvider clock, TimeSpan retention)
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset?> _ids = new();

    /// <summary>True when this call is the one to handle the message. False for a repeat, finished or running.</summary>
    public bool TryBegin(Guid id)
    {
        Prune();
        return _ids.TryAdd(id, null);
    }

    /// <summary>The handler finished. The id stays, so a later delivery of it is dropped.</summary>
    public void Complete(Guid id) => _ids[id] = clock.GetUtcNow() + retention;

    /// <summary>The handler failed. The id goes, so the delivery barakoCMS retries is handled again.</summary>
    public void Abandon(Guid id) => _ids.TryRemove(id, out _);

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var (id, until) in _ids)
        {
            if (until is { } t && t <= now) _ids.TryRemove(id, out _);
        }
    }
}
