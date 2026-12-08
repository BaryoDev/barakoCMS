using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Weasel.Storage;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// Which integration class one fixture is running, which jobs its hosts queued meanwhile, and the
/// message that says a class outside the serial list did. Holds no host and no xunit type, so the
/// rules are testable alone.
/// </summary>
/// <remarks>
/// <para>
/// FastEndpoints keeps one job queue per command type in a process-wide static, and every host that
/// starts workers overwrites it, so with two hosts alive a job can be woken on, and run by, the
/// wrong one. A class that queues jobs has to be serial. The classes that do are on
/// <c>scripts/test-collections.json</c> by a search, and this is the net under it: a class the
/// search missed fails, naming itself and the file to add, instead of writing to another host's
/// database on a run that happens to overlap.
/// </para>
/// <para>
/// It lives in the test project because the production queue needs nothing for it. The host's
/// Marten store takes a session listener (<see cref="JobRunGuardListener"/>), and the fixture tells
/// the ledger which class is running through xunit's test notifications. A fixture runs one test at
/// a time, and every host it builds shares its ledger, so a job saved by a host is blamed on the
/// class using that host, whatever collection count the run has. The lists the ledger reads are
/// generated from the serial list.
/// </para>
/// <para>
/// A job counts when it is saved inside a request, or on a test thread whose class is the running
/// one. A save with neither is a worker's follow-up to a job queued earlier and is left alone, with
/// one gap: a worker started from a test of the class now running carries that test's context, so
/// its follow-up counts against that class. Nothing in the saved record or the worker tells those
/// apart.
/// </para>
/// </remarks>
internal sealed class JobRunLedger(IReadOnlyDictionary<string, string> files, IReadOnlySet<string> serial)
{
    private readonly Lock _gate = new();
    private readonly SortedSet<string> _queued = [];
    private string? _running;

    /// <summary>A test of <paramref name="testClass"/> starts.</summary>
    public void Begin(string testClass)
    {
        lock (_gate)
        {
            _running = testClass;
            _queued.Clear();
        }
    }

    /// <summary>
    /// The running test ends. Returns the failure for the jobs it tried to queue, or null.
    /// </summary>
    public string? End(string testClass)
    {
        lock (_gate)
        {
            _running = null;
            if (_queued.Count == 0)
            {
                return null;
            }

            var failure = Message(testClass, _queued);
            _queued.Clear();
            return failure;
        }
    }

    /// <summary>A job was saved.</summary>
    /// <param name="command">The job's full command type name.</param>
    /// <param name="testThreadClass">The class xunit says is running on the saving thread, or null.</param>
    /// <param name="inRequest">Whether the job was saved while a request was being served.</param>
    public void Queued(string command, string? testThreadClass, bool inRequest)
    {
        lock (_gate)
        {
            if (_running is { } running && MustBeSerial(running) && (inRequest || testThreadClass == running))
            {
                _queued.Add(command);
            }
        }
    }

    /// <summary>True for an integration class that the serial list does not name.</summary>
    public bool MustBeSerial(string testClass) => files.ContainsKey(testClass) && !serial.Contains(testClass);

    /// <summary>The failure for <paramref name="testClass"/>, naming it, the command and the fix.</summary>
    public string Message(string testClass, IEnumerable<string> commands) =>
        $"{testClass} tried to queue a job ({string.Join(", ", commands)}) but is not in the serial list. "
        + "FastEndpoints keeps one job queue per command type in a process-wide static that every host start overwrites, "
        + "so the job can run against another host's database. "
        + $"Add \"{files.GetValueOrDefault(testClass, testClass)}\" to \"serial\" in scripts/test-collections.json with a one-line reason, "
        + "then run: python3 scripts/assign-test-collections.py";
}

/// <summary>
/// Tells the ledger about every job a host's Marten store is about to save.
/// </summary>
/// <remarks>
/// Only a job that is new, a command a queue handles and a record a worker could claim counts: a
/// claim, a retry, a dead letter, or a row a test seeded under a made-up queue is not a job queued
/// from a test. The listener never throws, so the request that queued the job runs as it would
/// without it; the fixture fails the test when it ends. Only the session's pending job operations
/// are read, so a save that holds no job costs a filter over its operations and no change tracking.
/// </remarks>
internal sealed class JobRunGuardListener(
    JobRunLedger ledger,
    Func<string, bool>? isJobCommand = null,
    Func<string?>? testThreadClass = null,
    Func<bool>? inRequest = null) : DocumentSessionListenerBase
{
    private readonly Func<string, bool> _isJobCommand = isJobCommand ?? FastEndpointsResolver.IsJobCommand;
    private readonly Func<string?> _testThreadClass = testThreadClass ?? (() => TestContext.Current.TestClass?.TestClassName);
    private readonly Func<bool> _inRequest = inRequest ?? (() => new HttpContextAccessor().HttpContext is not null);

    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        foreach (var operation in session.PendingChanges.OperationsFor<JobRecord>())
        {
            if (operation is IDocumentStorageOperation { Document: JobRecord job }
                && IsNew(job)
                && _isJobCommand(job.CommandType))
            {
                ledger.Queued(job.CommandType, _testThreadClass(), _inRequest());
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>A record no worker has touched: waiting, never attempted, not complete.</summary>
    internal static bool IsNew(JobRecord job) =>
        job.State == JobState.Pending && job.AttemptCount == 0 && !job.IsComplete;
}
