using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// Counts the client connections a test container holds five times a second and keeps the highest,
/// so a run shows how close it came to <c>max_connections</c>. Postgres keeps no peak of its own.
/// </summary>
/// <remarks>
/// A sample can miss a spike shorter than the interval, so the peak is a floor, never an exact
/// figure. It holds one connection of its own, which the count includes. A sample that fails is
/// counted and the next tick opens a new connection, so one failure does not end the sampling, and
/// nothing here throws into a test run.
/// </remarks>
internal sealed class ConnectionPeak : IAsyncDisposable
{
    private const string Count = "select count(*) from pg_stat_activity where backend_type = 'client backend'";

    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _peak;
    private int _failed;

    private ConnectionPeak(string connectionString) => _loop = Task.Run(() => SampleAsync(connectionString));

    public static ConnectionPeak Start(string connectionString) => new(connectionString);

    /// <summary>The most client connections seen so far, this sampler's own included.</summary>
    public int Peak => Volatile.Read(ref _peak);

    /// <summary>How many samples failed, so a low peak can be told from a sampler that saw little.</summary>
    public int Failed => Volatile.Read(ref _failed);

    private async Task SampleAsync(string connectionString)
    {
        using var timer = new PeriodicTimer(Interval);
        NpgsqlConnection? connection = null;
        try
        {
            do
            {
                connection = await SampleOnceAsync(connection, connectionString);
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
            // Stopped, possibly mid-query. What was seen stays.
        }
        finally
        {
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }
        }
    }

    /// <summary>One sample. A failure is counted and the connection dropped, so the next tick starts afresh.</summary>
    private async Task<NpgsqlConnection?> SampleOnceAsync(NpgsqlConnection? connection, string connectionString)
    {
        try
        {
            if (connection is null)
            {
                connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(_stop.Token);
            }

            await using var command = new NpgsqlCommand(Count, connection);
            var seen = Convert.ToInt32(await command.ExecuteScalarAsync(_stop.Token));
            if (seen > Peak)
            {
                Volatile.Write(ref _peak, seen);
            }

            return connection;
        }
        catch (Exception) when (!_stop.IsCancellationRequested)
        {
            Interlocked.Increment(ref _failed);
            if (connection is not null)
            {
                await connection.DisposeAsync();
            }

            return null;
        }
    }

    /// <summary>The environment variable naming a folder the report line is also written into, for CI to upload.</summary>
    public const string ReportDirectoryVariable = "BARAKO_TEST_REPORT_DIR";

    /// <summary>
    /// Says where this container's peak went: the error stream, the job summary when GitHub sets one,
    /// and a file in the report folder when one is named. A passing run shows no test output, so the
    /// error stream alone is only read after a failure.
    /// </summary>
    public string Report(int limit, int hosts)
    {
        var line = $"IntegrationTestFixture: at least {Peak} client connections of {limit} on this container "
            + $"(sampled every {Interval.TotalMilliseconds:0} ms, {Failed} sample(s) failed, {hosts} host(s) built).";
        Console.Error.WriteLine(line);
        Append(Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY"), "- " + line + Environment.NewLine);
        if (Environment.GetEnvironmentVariable(ReportDirectoryVariable) is { Length: > 0 } directory)
        {
            Append(Path.Combine(directory, $"connections-{Guid.NewGuid():N}.txt"), line + Environment.NewLine);
        }

        return line;
    }

    private static void Append(string? path, string text)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.AppendAllText(path, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"IntegrationTestFixture: could not write the connection report to {path}: {e.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
