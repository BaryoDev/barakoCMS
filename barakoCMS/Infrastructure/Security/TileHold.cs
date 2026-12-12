namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// Keeps a tile fetch's place under the fetch cap (<see cref="TileRuns"/>) for as long as a module's tile source still runs.
/// </summary>
/// <remarks>
/// A source that ignores its token goes on after the caller has been answered. If the place were given back when the request
/// ends, repeated calls could pile up running sources with no bound. The limiter makes one for each fetch, the route
/// hands it the source's task, and the place is given back when that task has ended, whether the request ended first or not.
/// </remarks>
internal sealed class TileHold
{
    public const string Key = "barakocms.tile-hold";

    private Task? _running;

    /// <summary>The hold the limiter made for this request, or one nothing waits on when the request did not pass the limiter.</summary>
    public static TileHold From(HttpContext context) =>
        context.Items.TryGetValue(Key, out var held) && held is TileHold hold ? hold : new TileHold();

    /// <summary>Records the task whose end gives the place back. It must not fault, so cleanup that belongs to it is run inside it.</summary>
    public void Hold(Task finished) => Volatile.Write(ref _running, finished);

    /// <summary>Gives <paramref name="place"/> back now, or when the held task ends.</summary>
    public void Release(IDisposable place)
    {
        if (Volatile.Read(ref _running) is { IsCompleted: false } running)
        {
            running.ContinueWith(_ => Free(place), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return;
        }

        Free(place);
    }

    private static void Free(IDisposable place)
    {
        try
        {
            place.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // The host stopped and took the limiter with it.
        }
    }
}
