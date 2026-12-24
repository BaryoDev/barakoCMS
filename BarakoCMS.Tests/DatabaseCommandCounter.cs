using System.Collections.Concurrent;
using System.Diagnostics;

namespace BarakoCMS.Tests;

/// <summary>
/// The database commands sent while one piece of work runs, read from Npgsql's own tracing, so a
/// command sent on a bare connection is counted the same as one Marten sends.
/// </summary>
/// <remarks>
/// Only commands in the trace started here are kept, so other tests running at the same time, and
/// their hosts polling in the background, are not counted.
/// </remarks>
internal static class DatabaseCommandCounter
{
    public static async Task<IReadOnlyList<string>> RecordAsync(Func<Task> work)
    {
        var commands = new ConcurrentQueue<(ActivityTraceId Trace, string Sql)>();

        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.statement") ?? activity.GetTagItem("db.query.text")) is string sql)
                {
                    commands.Enqueue((activity.TraceId, sql));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var before = Activity.Current;
        Activity.Current = null;
        using var root = new Activity("database-command-count").SetIdFormat(ActivityIdFormat.W3C).Start();
        try
        {
            await work();
        }
        finally
        {
            root.Stop();
            Activity.Current = before;
        }

        return commands.Where(c => c.Trace == root.TraceId).Select(c => c.Sql).ToList();
    }
}
