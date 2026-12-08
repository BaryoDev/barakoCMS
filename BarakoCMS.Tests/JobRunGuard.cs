using System.Reflection;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Xunit;
using Xunit.v3;

[assembly: BarakoCMS.Tests.JobRunGuardAttribute]

namespace BarakoCMS.Tests;

/// <summary>
/// Which integration classes are running, which of them queued a job from outside the serial list,
/// and the message that says so. Holds no host and no xunit type, so the rules are testable alone.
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
/// Marten store takes a session listener (<see cref="JobRunGuardListener"/>), and the class that is
/// running comes from xunit's hooks (<see cref="JobRunGuardAttribute"/>). The lists it reads are
/// generated from the serial list whatever the collection count is, so it holds the same with one
/// collection or several.
/// </para>
/// <para>
/// A job is blamed on the class xunit says is running on the thread that stored it. A request runs
/// on a thread of the host's own, where no test context flows, so a job stored inside a request is
/// blamed on every running class that is not serial; with one collection that is at most one. A job
/// stored with neither a running class nor a request is a worker's follow-up to a job queued
/// earlier, and is not blamed on whichever class runs now.
/// </para>
/// </remarks>
internal sealed class JobRunLedger(IReadOnlyDictionary<string, string> files, IReadOnlySet<string> serial)
{
    /// <summary>The ledger every test host and the assembly hook share.</summary>
    public static readonly JobRunLedger Shared = new(IntegrationClassLists.Files, IntegrationClassLists.Serial);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _running = [];
    private readonly Dictionary<string, SortedSet<string>> _queued = [];

    /// <summary>A test of <paramref name="testClass"/> starts.</summary>
    public void Enter(string testClass)
    {
        lock (_gate)
        {
            _running[testClass] = _running.GetValueOrDefault(testClass) + 1;
        }
    }

    /// <summary>
    /// A test of <paramref name="testClass"/> ends. Returns the failure for the jobs the class queued
    /// since its last test ended, or null.
    /// </summary>
    public string? Leave(string testClass)
    {
        lock (_gate)
        {
            var remaining = _running.GetValueOrDefault(testClass) - 1;
            if (remaining > 0)
            {
                _running[testClass] = remaining;
            }
            else
            {
                _running.Remove(testClass);
            }

            return _queued.Remove(testClass, out var commands) ? Message(testClass, commands) : null;
        }
    }

    /// <summary>A job was stored.</summary>
    /// <param name="command">The job's full command type name.</param>
    /// <param name="testClass">The class xunit says is running on the storing thread, or null.</param>
    /// <param name="inRequest">Whether the job was stored while a request was being served.</param>
    public void Queued(string command, string? testClass, bool inRequest)
    {
        lock (_gate)
        {
            List<string> callers = testClass is not null && _running.ContainsKey(testClass)
                ? [testClass]
                : inRequest ? [.. _running.Keys] : [];
            foreach (var caller in callers.Where(MustBeSerial))
            {
                if (!_queued.TryGetValue(caller, out var commands))
                {
                    _queued[caller] = commands = [];
                }

                commands.Add(command);
            }
        }
    }

    /// <summary>True for an integration class that the serial list does not name.</summary>
    public bool MustBeSerial(string testClass) => files.ContainsKey(testClass) && !serial.Contains(testClass);

    /// <summary>The failure for <paramref name="testClass"/>, naming it, the command and the fix.</summary>
    public string Message(string testClass, IEnumerable<string> commands) =>
        $"{testClass} queued a job ({string.Join(", ", commands)}) but is not in the serial list. "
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
/// without it; <see cref="JobRunGuardAttribute"/> fails the test.
/// </remarks>
internal sealed class JobRunGuardListener(
    JobRunLedger ledger,
    Func<string, bool>? isJobCommand = null,
    Func<string?>? runningClass = null,
    Func<bool>? inRequest = null) : DocumentSessionListenerBase
{
    private readonly Func<string, bool> _isJobCommand = isJobCommand ?? FastEndpointsResolver.IsJobCommand;
    private readonly Func<string?> _runningClass = runningClass ?? (() => TestContext.Current.TestClass?.TestClassName);
    private readonly Func<bool> _inRequest = inRequest ?? (() => new HttpContextAccessor().HttpContext is not null);

    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        foreach (var job in session.PendingChanges.AllChangedFor<JobRecord>())
        {
            if (IsNew(job) && _isJobCommand(job.CommandType))
            {
                ledger.Queued(job.CommandType, _runningClass(), _inRequest());
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>A record no worker has touched: waiting, never attempted, not complete.</summary>
    internal static bool IsNew(JobRecord job) =>
        job.State == JobState.Pending && job.AttemptCount == 0 && !job.IsComplete;
}

/// <summary>
/// Around every test, tells the ledger which class is running, and fails the test that queued a job
/// from a class outside the serial list.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class JobRunGuardAttribute : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest, IXunitTest test) =>
        JobRunLedger.Shared.Enter(test.TestCase.TestClass.TestClassName);

    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (JobRunLedger.Shared.Leave(test.TestCase.TestClass.TestClassName) is { } failure)
        {
            throw new InvalidOperationException(failure);
        }
    }
}
