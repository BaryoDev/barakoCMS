using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// Counts the client connections a test container holds once a second and keeps the highest, so a
/// run shows how close it came to <c>max_connections</c>. Postgres keeps no peak of its own.
/// </summary>
/// <remarks>
/// It holds one connection of its own, which the count includes. A sample that fails (the container
/// is going away) is skipped, and nothing here throws into a test run.
/// </remarks>
internal sealed class ConnectionPeak : IAsyncDisposable
{
    private const string Count = "select count(*) from pg_stat_activity where backend_type = 'client backend'";

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _peak;

    private ConnectionPeak(string connectionString) => _loop = Task.Run(() => SampleAsync(connectionString));

    public static ConnectionPeak Start(string connectionString) => new(connectionString);

    /// <summary>The most client connections seen so far, this sampler's own included.</summary>
    public int Peak => Volatile.Read(ref _peak);

    private async Task SampleAsync(string connectionString)
    {
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(_stop.Token);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                await using var command = new NpgsqlCommand(Count, connection);
                var seen = Convert.ToInt32(await command.ExecuteScalarAsync(_stop.Token));
                if (seen > Peak)
                {
                    Volatile.Write(ref _peak, seen);
                }
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (Exception)
        {
            // Stopped, or the container went first. What was seen stays.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
