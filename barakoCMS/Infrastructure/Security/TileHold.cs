namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// Keeps a tile fetch's place under the fetch cap (<see cref="TileRuns"/>) after the request ends, while a module's tile
/// source still runs within its time limit.
/// </summary>
/// <remarks>
/// A caller who leaves does not stop the source, so if the place were given back when the request ends, leaving and
/// fetching again would start runs without the cap. The limiter makes one hold for each fetch, the route hands it a task that
/// ends when the source has ended or its time limit has passed, whichever comes first, and the place is given back then. A
/// source still going after its limit is counted as a stray of its source instead (<c>ScreenTileStrays</c>), which is
/// what bounds it from then on.
/// </remarks>
internal sealed class TileHold
{
    public const string Key = "barakocms.tile-hold";

    private Task? _running;

    /// <summary>The hold the limiter made for this request, or one nothing waits on when the request did not pass the limiter.</summary>
    public static TileHold From(HttpContext context) =>
        context.Items.TryGetValue(Key, out var held) && held is TileHold hold ? hold : new TileHold();

    /// <summary>Records the task whose end gives the place back. It must never fault.</summary>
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
