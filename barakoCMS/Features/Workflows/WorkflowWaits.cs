using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Logging;
using barakoCMS.Models;
using Marten;
using Marten.Patching;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Resumes parked runs, for a signal and for the check made once a park is stored. The deadline is
/// resumed by the runner's claim, which is the same write.
/// </summary>
/// <remarks>
/// <para>
/// Every resume is one write of the run, loaded and saved with its version, so it is the claim. The
/// runner's claim of an attempt (<c>WorkflowRunner.TryClaimAsync</c>) works the same way, and
/// <c>WorkflowRun</c> has optimistic concurrency for it. A condition, a deadline and another node can
/// all try at once: one save lands, the others are refused, load the run again, find the attempt no
/// longer parked and leave it. A resume that wins puts the attempt back to Pending, and the runner
/// claims it like any other.
/// </para>
/// <para>
/// A run is found by the key it is parked on, which is indexed, so a signal reads only the runs that
/// wait on that key, a page at a time by id. For a trigger that reads the truth
/// (<see cref="IWorkflowWaitTrigger.ChecksCurrentState"/>) one signal does a bounded amount of work,
/// since it can run inside the shared projection daemon: the condition is asked once per expected
/// value and baseline, at most <see cref="WorkflowWaitLimits.MaxSignalFanOut"/> runs are resumed here, and the
/// rest, with any run this call failed on, are marked due in one statement for the runner, which asks
/// the trigger again for each. A trigger trusted on the signal's value cannot be asked later, so its
/// signal reads every page and resumes every run that matches, in the caller's time.
/// </para>
/// <para>
/// One run that cannot be read or written does not stop the others. It is logged at warning with its
/// id, and for a trigger that reads the truth it is left to the runner as above. Its deadline, which
/// reads the truth before it takes the timeout, is the last net.
/// </para>
/// </remarks>
internal sealed class WorkflowWaits(IDocumentStore store, IDocumentSession scope, IServiceProvider services, ILogger<WorkflowWaits> logger)
    : IWorkflowWaits
{
    private const int Tries = 3;

    private const int Batch = WorkflowWaitLimits.MaxSignalFanOut;

    public async Task<int> SignalAsync(string kind, string key, string? value, DateTimeOffset? occurredAt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(key)) return 0;

        var trigger = TriggerFor(kind);
        var tally = new Tally();

        if (trigger is { ChecksCurrentState: true })
        {
            await SignalCheckedAsync(trigger, kind, key, tally, ct);
        }
        else
        {
            await SignalTrustedAsync(kind, key, value, occurredAt, tally, ct);
        }

        if (tally.Failed > 0)
        {
            logger.LogWarning(
                "A signal on {Kind} could not resume {Failed} parked run(s). They wait for the runner or their deadline",
                LogSafe.Value(kind), tally.Failed);
        }

        if (tally.Resumed > 0)
        {
            logger.LogDebug("A signal on {Kind} resumed {Count} parked run(s)", LogSafe.Value(kind), tally.Resumed);
        }

        return tally.Resumed;
    }

    /// <summary>
    /// The first page of runs on the key is resumed here, with the condition asked once per expected
    /// value and baseline. Runs past the page, and runs this call failed on, are marked due for the runner.
    /// </summary>
    private async Task SignalCheckedAsync(IWorkflowWaitTrigger trigger, string kind, string key, Tally tally, CancellationToken ct)
    {
        var page = await ParkedPageAsync(key, after: null, ct);
        var settled = new List<Guid>();
        var asked = new Dictionary<string, bool?>(StringComparer.Ordinal);

        foreach (var (id, wait) in page.Take(Batch))
        {
            if (wait is null || !Matches(wait, kind, key))
            {
                settled.Add(id);
                continue;
            }

            var holds = await HoldsAsync(trigger, wait, asked, ct);
            var resumed = holds is true
                ? await TryResumeAsync(id, w => Matches(w, kind, key) && SameAnswer(w, wait), ct)
                : holds;

            if (resumed is null)
            {
                tally.Failed++;
                continue;
            }

            if (resumed.Value) tally.Resumed++;
            settled.Add(id);
        }

        if (page.Count > Batch || tally.Failed > 0) await MarkDueAsync(key, settled, ct);
    }

    /// <summary>Every run on the key, a page at a time, resumed when the signal's value and time match its wait.</summary>
    private async Task SignalTrustedAsync(string kind, string key, string? value, DateTimeOffset? occurredAt, Tally tally, CancellationToken ct)
    {
        Guid? after = null;

        while (true)
        {
            var page = await ParkedPageAsync(key, after, ct);

            foreach (var (id, wait) in page.Take(Batch))
            {
                if (wait is null || !Matches(wait, kind, key) || !Trusts(wait, value, occurredAt)) continue;

                var resumed = await TryResumeAsync(id, w => Matches(w, kind, key) && Trusts(w, value, occurredAt), ct);
                if (resumed is null) tally.Failed++;
                else if (resumed.Value) tally.Resumed++;
            }

            if (page.Count <= Batch) return;
            after = page[Batch - 1].Id;
        }
    }

    /// <summary>
    /// Up to one more than <see cref="Batch"/> runs parked on the key, after <paramref name="after"/>
    /// by id. Keyed on the id, so a run another writer resumes meanwhile does not shift the next page
    /// and none is skipped.
    /// </summary>
    /// <returns>Each run's open wait, or null for a run with none.</returns>
    private async Task<List<(Guid Id, WorkflowWait? Wait)>> ParkedPageAsync(string key, Guid? after, CancellationToken ct)
    {
        await using var read = store.QuerySession(scope.TenantId);

        var query = read.Query<WorkflowRun>().Where(r => r.ParkedKey == key);
        if (after is { } last) query = query.Where(r => r.Id.CompareTo(last) > 0);

        var runs = await query.OrderBy(r => r.Id).Take(Batch + 1).ToListAsync(ct);

        return [.. runs.Select(r => (r.Id, r.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait))];
    }

    /// <summary>
    /// Whether the condition of <paramref name="wait"/> holds, asked once per expected value and
    /// baseline for one signal. Null when the trigger could not answer, which is logged.
    /// </summary>
    private async Task<bool?> HoldsAsync(IWorkflowWaitTrigger trigger, WorkflowWait wait, Dictionary<string, bool?> asked, CancellationToken ct)
    {
        // A wait is judged by what it expects and what it was parked against: two runs on one entry and
        // field at different times hold different baselines, and one's answer is not the other's.
        var expect = (wait.Expect is null ? "none" : "value:" + wait.Expect) + "\u0000" + (wait.Baseline ?? string.Empty);
        if (asked.TryGetValue(expect, out var known)) return known;

        bool? holds;
        try
        {
            holds = await trigger.IsMetAsync(wait, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A signal on {Kind} could not ask whether a wait is met", LogSafe.Value(wait.Kind));
            holds = null;
        }

        asked[expect] = holds;
        return holds;
    }

    /// <summary>One run's resume. Null when it failed, which is logged with the run's id and does not stop the others.</summary>
    private async Task<bool?> TryResumeAsync(Guid id, Func<WorkflowWait, bool> accepts, CancellationToken ct)
    {
        try
        {
            return await ResumeAsync(id, WorkflowResume.ConditionMet, accepts, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A signal could not resume the parked run {RunId}", id);
            return null;
        }
    }

    /// <summary>
    /// Marks every run on the key this call did not settle as due now, in one statement however many
    /// there are. The runner reads a parked run that is due before its deadline as one a signal named:
    /// it asks the trigger, resumes the run when the wait is met and puts it back to its deadline when
    /// it is not. Only <c>NextDueAt</c> changes, so a writer that holds the run and saves it later
    /// writes its own value, and the deadline is the net for that run.
    /// </summary>
    private async Task MarkDueAsync(string key, List<Guid> settled, CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession(scope.TenantId);
            var done = settled.ToArray();
            DateTimeOffset? due = WorkflowRun.DueAtOnce;

            session.Patch<WorkflowRun>(r => r.ParkedKey == key && !r.Id.IsOneOf(done)).Set(r => r.NextDueAt, due);
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A signal could not hand the runs it did not resume to the runner. They wait for their deadline");
        }
    }

    private IWorkflowWaitTrigger? TriggerFor(string kind) =>
        services.GetServices<IWorkflowWaitTrigger>().FirstOrDefault(t => string.Equals(t.Kind, kind, StringComparison.Ordinal));

    private static bool Matches(WorkflowWait wait, string kind, string key) =>
        wait.ResumedBy is null
        && string.Equals(wait.Kind, kind, StringComparison.Ordinal)
        && string.Equals(wait.Key, key, StringComparison.Ordinal);

    /// <summary>Whether two waits ask the same question of the trigger: the same expected value and the same baseline.</summary>
    private static bool SameAnswer(WorkflowWait one, WorkflowWait other) =>
        string.Equals(one.Expect, other.Expect, StringComparison.Ordinal)
        && string.Equals(one.Baseline, other.Baseline, StringComparison.Ordinal);

    /// <summary>A trigger that does not read the truth is trusted on the value and the time of the signal.</summary>
    private static bool Trusts(WorkflowWait wait, string? value, DateTimeOffset? occurredAt) =>
        (wait.Expect is null || string.Equals(wait.Expect, value, StringComparison.OrdinalIgnoreCase))
        && (occurredAt is not { } at || wait.ParkedAt is not { } parked || at >= parked);

    /// <summary>
    /// Resumes the parked attempt of one run when <paramref name="accepts"/> says its wait is the one.
    /// </summary>
    /// <remarks>
    /// A callback uses it too, through <c>Callbacks.CallbackReceiver</c>: its wait is an ordinary wait of
    /// the attempt, found by its key, and the values read from the callback's body are put on it by
    /// <paramref name="stamp"/> in the same write that ends the wait. A callback wait can be ended while
    /// the attempt is still Running, when the callback arrives before the step has recorded its send.
    /// </remarks>
    /// <param name="stamp">Called on the wait of the attempt this call resumes, before it is saved.</param>
    /// <returns>True only for the call whose write landed.</returns>
    internal async Task<bool> ResumeAsync(
        Guid runId, WorkflowResume why, Func<WorkflowWait, bool> accepts, CancellationToken ct, Action<WorkflowWait>? stamp = null)
    {
        for (var tries = 0; tries < Tries; tries++)
        {
            await using var session = store.LightweightSession(scope.TenantId);

            var run = await session.LoadAsync<WorkflowRun>(runId, ct);
            var attempt = run?.Actions.FirstOrDefault(a => a.Wait is { } w && IsOpen(a, w) && accepts(w));

            if (run is null || run.CancelledAt is not null || attempt?.Wait is not { } wait) return false;
            if (!run.Resume(attempt, why, DateTimeOffset.UtcNow)) return false;

            stamp?.Invoke(wait);

            session.Update(run);

            try
            {
                await session.SaveChangesAsync(ct);
                return true;
            }
            catch (Exception ex) when (ConcurrencyConflict.Is(ex))
            {
                // Another resumer, a cancel or the runner wrote the run first. Read it again: if the
                // attempt is no longer parked there is nothing left to do.
            }
        }

        return false;
    }

    private static bool IsOpen(WorkflowActionAttempt attempt, WorkflowWait wait) =>
        attempt.Status == AttemptStatus.Parked
        || (attempt.Status == AttemptStatus.Running && wait.Kind == WorkflowWait.CallbackKind);

    /// <summary>
    /// Asks the trigger whether the wait a run has just parked on is already met, and resumes the run
    /// when it is. Closes the gap between the trigger's first check and the park being stored.
    /// </summary>
    /// <returns>True when this call resumed the run.</returns>
    internal async Task<bool> ResumeIfMetAsync(Guid runId, CancellationToken ct)
    {
        WorkflowWait? wait;

        await using (var read = store.QuerySession(scope.TenantId))
        {
            var run = await read.LoadAsync<WorkflowRun>(runId, ct);
            wait = run?.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait;
        }

        if (wait is null || wait.ResumedBy is not null) return false;

        var trigger = TriggerFor(wait.Kind);
        if (trigger is null || !await trigger.IsMetAsync(wait, ct)) return false;

        return await ResumeAsync(runId, WorkflowResume.ConditionMet, w => w.ResumedBy is null && w.Key == wait.Key && w.Kind == wait.Kind, ct);
    }

    private sealed class Tally
    {
        public int Resumed { get; set; }

        public int Failed { get; set; }
    }
}
