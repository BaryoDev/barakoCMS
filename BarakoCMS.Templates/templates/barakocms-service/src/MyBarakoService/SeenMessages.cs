namespace MyBarakoService;

/// <summary>What <see cref="SeenMessages.TryBegin"/> decided about a message id.</summary>
public enum BeginResult
{
    /// <summary>First time seen. The caller handles the message, then calls Complete or Abandon.</summary>
    Started,

    /// <summary>Another copy of this message is being handled now. It may still fail.</summary>
    InFlight,

    /// <summary>A copy of this message was handled already.</summary>
    Seen,

    /// <summary>The store is full of messages being handled. Nothing was recorded.</summary>
    Full,
}

/// <summary>
/// Which message ids this service has handled or is handling. A message is delivered at least once,
/// so the same id can arrive twice, and two copies can arrive at the same moment.
/// </summary>
/// <remarks>
/// <para>
/// Finished ids are remembered for <c>retention</c>, and at most <c>maxEntries</c> ids are held. At the
/// cap the oldest finished id is forgotten early, which is the same as a restart forgetting it. Expiry
/// pops from the front of a queue, so each id is looked at once and a call costs O(1) on average.
/// </para>
/// <para>
/// An id being handled is kept apart from a finished one. A copy that arrives while the first is
/// still running must not be answered as done: the first can still fail, and barakoCMS would have
/// marked the message delivered on the copy's answer.
/// </para>
/// <para>
/// This store is in memory. A restart forgets every id, and a second instance does not share it.
/// See the README before relying on it.
/// </para>
/// </remarks>
public sealed class SeenMessages(TimeProvider clock, TimeSpan retention, int maxEntries = 100_000)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DateTimeOffset?> _ids = new();
    private readonly Queue<(Guid Id, DateTimeOffset Until)> _finished = new();

    /// <summary>Ids held now, finished and in flight.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _ids.Count;
        }
    }

    public BeginResult TryBegin(Guid id)
    {
        lock (_gate)
        {
            ExpireFinished();

            if (_ids.TryGetValue(id, out var until))
                return until is null ? BeginResult.InFlight : BeginResult.Seen;

            if (_ids.Count >= maxEntries && !ForgetOldestFinished())
                return BeginResult.Full;

            _ids[id] = null;
            return BeginResult.Started;
        }
    }

    /// <summary>The handler finished. The id stays, so a later delivery of it is dropped.</summary>
    public void Complete(Guid id)
    {
        lock (_gate)
        {
            if (!_ids.TryGetValue(id, out var until) || until is not null) return;

            var expires = clock.GetUtcNow() + retention;
            _ids[id] = expires;
            _finished.Enqueue((id, expires));
        }
    }

    /// <summary>The handler failed. The id goes, so the delivery barakoCMS retries is handled again.</summary>
    public void Abandon(Guid id)
    {
        lock (_gate)
        {
            // Only an id still in flight: a finished id is in the queue and leaves through it.
            if (_ids.TryGetValue(id, out var until) && until is null) _ids.Remove(id);
        }
    }

    private void ExpireFinished()
    {
        var now = clock.GetUtcNow();
        while (_finished.TryPeek(out var oldest) && oldest.Until <= now)
        {
            _finished.Dequeue();
            _ids.Remove(oldest.Id);
        }
    }

    private bool ForgetOldestFinished()
    {
        if (!_finished.TryDequeue(out var oldest)) return false;

        _ids.Remove(oldest.Id);
        return true;
    }
}
