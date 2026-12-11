using System.Collections.Concurrent;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// What one run captured: its items, its canned answers and its bounds. Safe for scopes that run at the same time.
/// </summary>
/// <remarks>
/// The items are bounded by count and by text (<see cref="OutboundCaptureLimits"/>). The canned answers are bounded
/// by their own count and by the size of each body, and none of their text counts against the bytes of the items.
/// </remarks>
internal sealed class CaptureState
{
    private readonly object _gate = new();
    private readonly List<CapturedOutbound> _items = [];
    private readonly Dictionary<string, CannedResponse> _responses = new(StringComparer.Ordinal);
    private int _bytes;
    private bool _truncated;

    public IReadOnlyList<CapturedOutbound> Items
    {
        get
        {
            lock (_gate)
            {
                return [.. _items];
            }
        }
    }

    public bool Truncated
    {
        get
        {
            lock (_gate)
            {
                return _truncated;
            }
        }
    }

    /// <summary>Keeps the item, with each field cut to what the bounds leave. False when the count or the text bound was already reached.</summary>
    public bool Add(string kind, string tenant, IReadOnlyDictionary<string, string?> fields)
    {
        lock (_gate)
        {
            if (_items.Count >= OutboundCaptureLimits.MaxItems || _bytes >= OutboundCaptureLimits.MaxBytes)
            {
                _truncated = true;
                return false;
            }

            var kept = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var (name, value) in fields ?? new Dictionary<string, string?>())
            {
                var room = Math.Min(OutboundCaptureLimits.MaxFieldBytes, OutboundCaptureLimits.MaxBytes - _bytes);
                var text = value is null ? null : OutboundCapture.CutTo(value, room);
                _truncated |= text is not null && text.Length < value!.Length;
                _bytes += text is null ? 0 : Encoding.UTF8.GetByteCount(text);
                kept[name] = text;
            }

            _items.Add(new CapturedOutbound(kind, tenant, kept));
            return true;
        }
    }

    public void SetResponse(string key, CannedResponse response)
    {
        lock (_gate)
        {
            if (_responses.Count >= OutboundCaptureLimits.MaxResponses && !_responses.ContainsKey(key))
            {
                return;
            }

            _responses[key] = response with { Body = response.Body is null ? null : OutboundCapture.CutTo(response.Body, OutboundCaptureLimits.MaxFieldBytes) };
        }
    }

    public CannedResponse ResponseFor(string key)
    {
        lock (_gate)
        {
            return key is not null && _responses.TryGetValue(key, out var response) ? response : CannedResponse.Default;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _items.Clear();
            _responses.Clear();
            _bytes = 0;
            _truncated = false;
        }
    }
}

/// <summary>
/// The capture state of each run that is open, by scratch slug. A run has one slug, so every scope the run opens for
/// it (the workflow runner opens one for each attempt) reads and writes one list, one bound and one set of answers.
/// </summary>
/// <remarks>
/// A state is made by <see cref="Begin"/> and only for a scratch slug, and it is removed by <see cref="End"/> when the
/// run ends, so nothing stays after it but the end time on the run's mark. A scope of a slug nobody began keeps a state of its own.
/// </remarks>
internal sealed class OutboundCaptureRegistry(TimeProvider? clock = null)
{
    private readonly ConcurrentDictionary<string, CaptureState> _runs = new(StringComparer.Ordinal);

    /// <summary>The clock a run's end is read from, so the HTTP handler and the end of a run agree on the time.</summary>
    public TimeProvider Clock { get; } = clock ?? TimeProvider.System;

    /// <summary>How many runs are open.</summary>
    internal int Open => _runs.Count;

    /// <exception cref="ArgumentException"><paramref name="slug"/> is not a scratch slug.</exception>
    public CaptureState Begin(string slug)
    {
        if (!ScratchTenants.IsScratch(slug))
        {
            throw new ArgumentException("Only a scratch tenant's run has a capture to keep.", nameof(slug));
        }

        ScratchRunMark.Open(slug);
        return _runs.GetOrAdd(slug, _ => new CaptureState());
    }

    /// <summary>The state of the open run for <paramref name="slug"/>, or null.</summary>
    public CaptureState? Find(string slug) => slug is not null && _runs.TryGetValue(slug, out var state) ? state : null;

    /// <summary>Empties the capture of the run, for the next case. Does nothing when no run is open for the slug.</summary>
    public void Reset(string slug) => Find(slug)?.Reset();

    /// <summary>Removes the capture and tells every copy of the run's mark that the run ended, at the time of <see cref="Clock"/>.</summary>
    public void End(string slug)
    {
        _runs.TryRemove(slug, out _);
        ScratchRunMark.Close(slug, Clock.GetUtcNow());
    }
}
