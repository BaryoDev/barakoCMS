using System.Collections.Concurrent;
using barakoCMS.Infrastructure.Multitenancy;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// One scratch run, as the execution context carries it: the slug, and when the run ended. The object is shared by every
/// copy of the context, so work a run started and did not await sees the end when the run is over.
/// </summary>
internal sealed class ScratchRunHandle(string slug)
{
    /// <summary>The end time of a run whose end was not seen, which counts as just ended for good.</summary>
    internal static readonly DateTimeOffset EndedAtUnknown = DateTimeOffset.MaxValue;

    private long _endedAt;
    private int _warned;

    public string Slug { get; } = slug;

    /// <summary>When the run ended, or null while it is live. Set once.</summary>
    public DateTimeOffset? EndedAt => Volatile.Read(ref _endedAt) is var ticks and not 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>Records the end of the run. The first call wins.</summary>
    public void End(DateTimeOffset at) => Interlocked.CompareExchange(ref _endedAt, at.UtcTicks, 0);

    /// <summary>True the first time it is asked for each <paramref name="kind"/>, so a kind of line is logged once for the run.</summary>
    public bool FirstWarning(int kind) => (Interlocked.Or(ref _warned, 1 << kind) & (1 << kind)) == 0;
}

/// <summary>
/// Which scratch run the code on this execution flow works for, so the one reader that cannot see a DI scope can
/// tell: <see cref="OutboundCaptureHandler"/>, which a pooled <c>HttpClient</c> handler chain holds.
/// </summary>
/// <remarks>
/// <para>
/// Armed where scratch work starts: <see cref="ScratchTenantRun"/> arms it around the delegate every scratch call
/// flows from, the workflow runner arms it around each attempt and each failure handler of a scratch tenant, and a
/// sender that is handed a tenant (the webhook, the CDN purge) arms it for its own request. A slug that is not a scratch
/// slug arms nothing, so a real tenant's flow never holds a mark and pays one read of an <see cref="AsyncLocal{T}"/> in
/// the handler.
/// </para>
/// <para>
/// The mark follows the execution context, and so does a copy of it that a timer, a loop or a task made while a run
/// was live keeps after the run. The run object is shared, and it says when the run ended, so the handler can tell a
/// call of a live run from a call that outlived it.
/// Work that does not flow the context has no mark: a thread started with <see cref="ExecutionContext.SuppressFlow"/>,
/// <c>UnsafeQueueUserWorkItem</c>, and a hosted service, which starts before any run. A request from such work is not
/// captured by the handler. Code that can tell whose tenant it works for arms the mark itself, as the senders above do,
/// and code that cannot has to ask <see cref="barakoCMS.Core.Interfaces.IOutboundCapture.Active"/> in its scope before it
/// sends.
/// </para>
/// </remarks>
internal static class ScratchRunMark
{
    private static readonly AsyncLocal<ScratchRunHandle?> Mark = new();
    private static readonly ConcurrentDictionary<string, ScratchRunHandle> Runs = new(StringComparer.Ordinal);

    /// <summary>The scratch run this flow works for, or null.</summary>
    public static ScratchRunHandle? Current => Mark.Value;

    /// <summary>The scratch slug this flow works for, or null.</summary>
    public static string? Slug => Mark.Value?.Slug;

    /// <summary>Starts the run of <paramref name="slug"/>, or returns the one that is open. It stays until <see cref="Close"/>.</summary>
    public static ScratchRunHandle Open(string slug) => Runs.GetOrAdd(slug, s => new ScratchRunHandle(s));

    /// <summary>Ends the run of <paramref name="slug"/> at <paramref name="at"/>. Every copy of its mark sees the end.</summary>
    public static void Close(string slug, DateTimeOffset at)
    {
        if (Runs.TryRemove(slug, out var run))
        {
            run.End(at);
        }
    }

    /// <summary>
    /// Marks the flow for the run of <paramref name="slug"/> until the result is disposed. Does nothing for null and for a
    /// slug that is not a scratch slug, and then allocates nothing. A scratch slug with no open run is marked with a run that
    /// has ended, so what it sends fails closed.
    /// </summary>
    public static Armed Arm(string? slug)
    {
        if (!ScratchTenants.IsScratch(slug))
        {
            return default;
        }

        var run = Runs.TryGetValue(slug!, out var open) ? open : EndedRun(slug!);
        var previous = Mark.Value;
        Mark.Value = run;
        return new Armed(previous, true);
    }

    private static ScratchRunHandle EndedRun(string slug)
    {
        var run = new ScratchRunHandle(slug);
        run.End(ScratchRunHandle.EndedAtUnknown);
        return run;
    }

    /// <summary>Puts back the mark the flow held before <see cref="Arm"/>.</summary>
    internal readonly struct Armed(ScratchRunHandle? previous, bool armed) : IDisposable
    {
        public void Dispose()
        {
            if (armed)
            {
                Mark.Value = previous;
            }
        }
    }
}
