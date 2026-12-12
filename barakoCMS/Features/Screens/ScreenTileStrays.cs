using System.Collections.Concurrent;

namespace barakoCMS.Features.Screens;

/// <summary>
/// How many runs of each tile source are still going after the caller was answered, by source name, on this host.
/// </summary>
/// <remarks>
/// A source that ignores its token (or never ends) leaves its task behind when the caller is answered at the timeout. The
/// fetch's place under the fetch caps is given back then, so one dead source cannot queue every other tile, but each
/// task left behind holds a scope, a token and perhaps a thread. A source with <see cref="PerSource"/> of them is not
/// started again until one ends. Other sources and tiles over saved queries are not touched. The count is for the host
/// and not for a tenant, since what leaks is the host's.
/// </remarks>
internal sealed class ScreenTileStrays
{
    public const int PerSource = 4;

    private static readonly long WarnEveryMilliseconds = 60_000;

    private readonly ConcurrentDictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _warned = new(StringComparer.Ordinal);

    /// <summary>Told the source and its new count each time one changes. For a test that waits for a stray to end.</summary>
    internal event Action<string, int>? Changed;

    public int Count(string source) => _counts.GetValueOrDefault(source);

    public bool Full(string source) => Count(source) >= PerSource;

    public void Add(string source) => Change(source, 1);

    public void Remove(string source) => Change(source, -1);

    /// <summary>True the first time it is asked for a source in a minute, so the log names a refused source once a minute.</summary>
    public bool ShouldWarn(string source)
    {
        var now = Environment.TickCount64;
        var due = false;
        _warned.AddOrUpdate(
            source,
            _ =>
            {
                due = true;
                return now;
            },
            (_, last) =>
            {
                due = now - last >= WarnEveryMilliseconds;
                return due ? now : last;
            });
        return due;
    }

    private void Change(string source, int by)
    {
        var now = _counts.AddOrUpdate(source, by, (_, held) => Math.Max(0, held + by));
        Changed?.Invoke(source, now);
    }
}
