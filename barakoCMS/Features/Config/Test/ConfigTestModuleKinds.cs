using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.Logging;
using Serilog;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The time one case has for the calls of module kinds, all of them together: an event and every kind it judges draw on the same
/// budget, so a case cannot take longer than a case may whatever the number of kinds it names.
/// </summary>
internal sealed class CaseBudget(TimeSpan total, ConfigTestStrays? strays = null, string tenant = "", TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _started = (clock ?? TimeProvider.System).GetTimestamp();
    private bool _spent;

    /// <summary>The calls core stopped waiting for and that are still going, which a new call is held back by.</summary>
    public ConfigTestStrays Strays { get; } = strays ?? new ConfigTestStrays();

    /// <summary>The tenant the case is run for, as the cap on calls still going counts it.</summary>
    public string Tenant { get; } = tenant;

    /// <summary>Starts the time again, for the next part of a case that has calls of its own to make: the event, and then the kinds judged after the workflows have run.</summary>
    public void Restart()
    {
        _spent = false;
        _started = _clock.GetTimestamp();
    }

    /// <summary>
    /// Says that a wait for all that was left has ended. The timer that ends one runs on a coarser clock than the time measured
    /// here and can be some milliseconds early, which would leave the next call a few of them to start in.
    /// </summary>
    public void Spend() => _spent = true;

    /// <summary>What is left, never less than nothing.</summary>
    public TimeSpan Remaining
    {
        get
        {
            var left = total - _clock.GetElapsedTime(_started);
            return _spent || left < TimeSpan.Zero ? TimeSpan.Zero : left;
        }
    }
}

/// <summary>
/// Runs the kinds of expected outcome and of event that modules added. A kind gets the value of the case and the scratch
/// tenant through <see cref="IConfigTestEventContext"/>, and nothing else, and it runs only from the runner of a test, inside
/// a scratch run.
/// </summary>
/// <remarks>
/// What a kind throws is never read: the case gets a sentence written here, and the log gets the type of the exception. Every
/// sentence a kind returns is cleaned of credentials and cut, and the count of what it may return is bounded, so a kind
/// cannot make the answer or the log longer than core allows.
/// </remarks>
internal static class ConfigTestModuleKinds
{
    /// <summary>The most module kinds one case may name in <c>expect</c>.</summary>
    public const int MaxKeysPerCase = 10;

    /// <summary>The most differences one kind may report for one case.</summary>
    public const int MaxDifferences = 10;

    /// <summary>The most problems one kind may report for one value.</summary>
    public const int MaxProblems = 5;

    /// <summary>The most workflow queueings one event makes.</summary>
    public const int MaxQueued = 100;

    internal const string Threw = "the module's code ended with an error, and its text is not shown";
    internal const string TimedOut = "the module's code did not end within the time a case has";
    internal const string NoAnswer = "the module's code gave no answer";
    internal const string NoModule = "no module on this server provides this kind";
    internal const string NotStarted = "the module's code was not started, since the time a case has was used up";
    internal const string Busy = "the module's code was not started, since too many calls of modules are still going";

    /// <summary>The most characters of a kind a module records for an item, and of the name of a field of it.</summary>
    public const int MaxKindLength = 100;

    /// <summary>The most fields one recorded item may have.</summary>
    public const int MaxRecordFields = 20;

    private const int Shown = 300;

    /// <summary>The sentences <paramref name="validate"/> returns for the kind <paramref name="name"/>, cleaned and cut. One sentence when it throws.</summary>
    public static IReadOnlyList<string> Problems(string name, Func<IReadOnlyList<string>?> validate)
    {
        try
        {
            return [.. (validate() ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Take(MaxProblems).Select(p => Clean(p)!)];
        }
        catch (Exception ex)
        {
            Log.Warning("A module's config test kind {Kind} threw {ExceptionType} while checking a value", Clean(name, 100), ex.GetType().Name);
            return ["The module's check of this value ended with an error, and its text is not shown."];
        }
    }

    /// <summary>
    /// What a case did, as a kind may read it: the captured items and the stored effects, the runs and the entries, every
    /// text cleaned of credentials and cut, as the answer's own are.
    /// </summary>
    public static ConfigTestJudgement Judgement(
        IReadOnlyList<CapturedOutbound> captured, IReadOnlyList<CapturedOutbound> effects, IReadOnlyList<WorkflowRun> runs,
        IReadOnlyDictionary<string, EntryOutcome> entries) => new(
        [.. captured.Concat(effects).Select(i => new CapturedOutbound(
            i.Kind, i.Tenant, i.Fields.ToDictionary(f => f.Key, f => Clean(f.Value, ConfigTestText.MaxLength))))],
        [.. runs.Select(r => new ConfigTestRunSummary(
            Clean(r.WorkflowName, 100) ?? string.Empty, r.Status.ToString(),
            [.. r.Actions.OrderBy(a => a.Ordinal).Select(a => new ConfigTestStepSummary(
                Clean(a.ActionType, 100) ?? string.Empty, a.Status.ToString(), Clean(a.Error, ConfigTestRunner.Shown)))]))],
        entries.ToDictionary(e => e.Key, e => new ConfigTestEntryState(Clean(e.Value.State, 100), e.Value.Status), StringComparer.Ordinal));

    /// <summary>The fields of an event as a JSON object: the ones a module added, and none of core's.</summary>
    public static JsonElement FieldsOf(TestCaseWhen when) => JsonSerializer.SerializeToElement(when.Extra ?? []);

    /// <summary>
    /// Judges each kind of expected outcome a module added that the case names, against what the case did. A key no module
    /// provides on this server fails the case, since the case was kept while one did.
    /// </summary>
    public static async Task<List<CaseFailure>> JudgeAsync(
        ConfigTestKinds kinds, TestCaseExpect? expect, ConfigTestJudgement judgement, CaseBudget budget, Microsoft.Extensions.Logging.ILogger logger,
        CancellationToken ct)
    {
        var failures = new List<CaseFailure>();
        foreach (var (key, value) in (expect?.Extra ?? []).OrderBy(e => e.Key, StringComparer.Ordinal).Take(MaxKeysPerCase))
        {
            var path = Clean(key, 120)!;
            if (kinds.Expectation(key) is not { } kind)
            {
                failures.Add(new CaseFailure(path, "a module that provides this kind", NoModule));
                continue;
            }

            try
            {
                var differences = await Bounded(token => kind.JudgeAsync(judgement, value, token), budget, ct);
                if (differences is null)
                {
                    failures.Add(new CaseFailure(path, "the module's check to answer", NoAnswer));
                    continue;
                }

                failures.AddRange(differences.Where(d => d is not null).Take(MaxDifferences).Select(d => new CaseFailure(
                    path + Clean(d.Path, 100), Clean(d.Expected, Shown), Clean(d.Actual, Shown))));
            }
            catch (NotStartedException ex)
            {
                failures.Add(new CaseFailure(path, "the module's check to run", ex.Busy ? Busy : NotStarted));
            }
            catch (CaseLimitException)
            {
                failures.Add(new CaseFailure(path, "the module's check to end", TimedOut));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning("A module's config test kind {Kind} threw {ExceptionType} while judging a case", path, ex.GetType().Name);
                failures.Add(new CaseFailure(path, "the module's check to run", Threw));
            }
        }

        return failures;
    }

    /// <summary>
    /// Raises the event <paramref name="name"/> in the scratch tenant, through a context that holds that tenant and nothing else.
    /// The failure that says why the event did not happen, or null.
    /// </summary>
    public static async Task<CaseFailure?> RaiseAsync(
        ScratchScope scope, string module, string name, IConfigTestEvent kind, TestCaseWhen when, Dictionary<string, Guid> ids,
        ConfigTestOptions limits, CaseBudget budget, Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct)
    {
        var context = new EventContext(scope, module, FieldsOf(when), ids, limits);
        try
        {
            var why = await Bounded(async token => await kind.RaiseAsync(context, token), budget, ct);
            return why is null ? null : new CaseFailure("when", $"the event {Clean(name, 120)} raised", Clean(why, Shown));
        }
        catch (NotStartedException ex)
        {
            return new CaseFailure("when", $"the event {Clean(name, 120)} raised", ex.Busy ? Busy : NotStarted);
        }
        catch (CaseLimitException)
        {
            return new CaseFailure("when", $"the event {Clean(name, 120)} raised", TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("A module's config test event {Kind} threw {ExceptionType}", Clean(name, 120), ex.GetType().Name);
            return new CaseFailure("when", $"the event {Clean(name, 120)} raised", Threw);
        }
        finally
        {
            // Whatever the event goes on doing after this, it can no longer save or queue.
            await context.CloseAsync();
        }
    }

    /// <summary>The wait for a kind ended at its limit. Not an exception a module can raise itself, so one it raises is never taken for it.</summary>
    private sealed class CaseLimitException : Exception;

    /// <summary>The call was not started: the time of the case was used up, or too many calls of modules are still going.</summary>
    private sealed class NotStartedException(bool busy) : Exception
    {
        public bool Busy { get; } = busy;
    }

    /// <summary>
    /// Waits for <paramref name="work"/> for at most <paramref name="timeout"/>, and stops waiting then even for work that ignores its
    /// token or blocks its thread before its first await: it starts on the thread pool, as a tile source does. The limit is a
    /// <see cref="CaseLimitException"/>. The caller's own token ending the wait is an <see cref="OperationCanceledException"/>.
    /// A thread that never returns stays the module's, and is not waited for.
    /// </summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, CaseBudget budget, CancellationToken ct)
    {
        // A timer counts whole milliseconds, so less than one is none.
        var timeout = budget.Remaining;
        if (timeout < TimeSpan.FromMilliseconds(1))
        {
            throw new NotStartedException(busy: false);
        }

        if (budget.Strays.Full(budget.Tenant))
        {
            throw new NotStartedException(busy: true);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        Task<T>? started = null;
        try
        {
            started = Task.Run(() => work(limit.Token), CancellationToken.None);

            // What the module's work does after the wait ended is nobody's to read.
            _ = started.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            return await started.WaitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            // Core stops waiting, and the call is counted for as long as it goes on.
            budget.Strays.GaveUp(budget.Tenant, started!);
            if (!ct.IsCancellationRequested && limit.IsCancellationRequested)
            {
                budget.Spend();
                throw new CaseLimitException();
            }

            throw;
        }
    }

    private static string? Clean(string? text, int max = Shown) => ConfigTestText.Clean(text, max);

    /// <summary>
    /// What an event may do: save and queue in the scratch tenant, and record in its capture. Built only for a scratch tenant's
    /// scope. Its calls go one at a time, and none is taken once the event has ended, whether it ended or core stopped waiting.
    /// </summary>
    private sealed class EventContext : IConfigTestEventContext
    {
        private readonly ScratchScope _scope;
        private readonly string _prefix;
        private readonly Dictionary<string, Guid> _ids;
        private readonly ConfigTestOptions _limits;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _ended = new();
        private volatile bool _closed;
        private int _queued;

        public EventContext(ScratchScope scope, string module, JsonElement fields, Dictionary<string, Guid> ids, ConfigTestOptions limits)
        {
            ConfigTestEntries.RequireScratch(scope);
            _scope = scope;
            _prefix = module + ".";
            Fields = fields;
            _ids = ids;
            _limits = limits;
        }

        public JsonElement Fields { get; }

        /// <summary>No call is taken from now on, one that is going on is cancelled, and the caller waits a moment for it to leave the session.</summary>
        public async Task CloseAsync()
        {
            _closed = true;
            await _ended.CancelAsync();
            try
            {
                await _gate.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (ObjectDisposedException)
            {
                // Nothing to wait for.
            }
        }

        public Guid? EntryId(string name)
        {
            lock (_ids)
            {
                return _ids.TryGetValue(name, out var id) ? id : null;
            }
        }

        public Task<ConfigTestSaveResult> SaveEntryAsync(
            string name, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct) =>
            InGateAsync(token => SaveAsync(name, type, data, token), ct);

        public Task QueueWorkflowsAsync(Guid entryId, string trigger, CancellationToken ct) =>
            InGateAsync(async token =>
            {
                await QueueAsync(entryId, trigger, token);
                return true;
            }, ct);

        public bool Record(string kind, IReadOnlyDictionary<string, string?> fields) =>
            !_closed
            && kind.Length <= MaxKindLength && kind.StartsWith(_prefix, StringComparison.Ordinal)
            && fields.Count <= MaxRecordFields && fields.Keys.All(n => n.Length <= MaxKindLength)
            && _scope.Services.GetRequiredService<IOutboundCapture>().Record(kind, fields);

        private static ObjectDisposedException Over() =>
            new(nameof(IConfigTestEventContext), "The event has ended, so it can no longer save or queue.");

        private async Task<T> InGateAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
        {
            if (_closed)
            {
                throw Over();
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _ended.Token);
            var held = false;
            try
            {
                await _gate.WaitAsync(linked.Token);
                held = true;
                if (_closed)
                {
                    throw Over();
                }

                return await body(linked.Token);
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw Over();
            }
            finally
            {
                if (held)
                {
                    _gate.Release();
                }
            }
        }

        private async Task<ConfigTestSaveResult> SaveAsync(
            string name, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct)
        {
            lock (_ids)
            {
                if (!TestCaseRules.IsKey(name) || _ids.ContainsKey(name))
                {
                    return new ConfigTestSaveResult(null, "the name is not a ref, or the case already uses it");
                }

                if (_ids.Count >= _limits.MaxEntriesPerCase)
                {
                    return new ConfigTestSaveResult(null, $"a case holds at most {_limits.MaxEntriesPerCase} entries");
                }
            }

            var values = data.Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value!);
            if (JsonSerializer.SerializeToUtf8Bytes(values).Length > ConfigTestOptions.MaxCaseBytes)
            {
                return new ConfigTestSaveResult(null, $"the values are more than {ConfigTestOptions.MaxCaseBytes / 1024} KiB");
            }

            var (saved, refusals) = await ConfigTestEntries.SaveAsync(_scope, type, values, ContentStatus.Draft, ct);
            if (saved is null)
            {
                return new ConfigTestSaveResult(null, ConfigTestEntries.RefusalText(refusals));
            }

            lock (_ids)
            {
                _ids[name] = saved.Id;
            }

            return new ConfigTestSaveResult(saved.Id, null);
        }

        private async Task QueueAsync(Guid entryId, string trigger, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(trigger) || trigger.Length > 100)
            {
                throw new InvalidOperationException("The trigger is not a trigger.");
            }

            if (++_queued > MaxQueued)
            {
                throw new InvalidOperationException("An event queues the workflows of at most " + MaxQueued + " triggers.");
            }

            var session = _scope.Services.GetRequiredService<IDocumentSession>();
            if (await ConfigTestEntries.ReadFreshAsync(_scope, entryId, ct) is not { } entry)
            {
                throw new InvalidOperationException("The entry is not there.");
            }

            var sequence = (await session.Events.FetchStreamAsync(entryId, token: ct)).Select(e => e.Sequence).DefaultIfEmpty(0).Max();
            await _scope.Services.GetRequiredService<IWorkflowRunQueue>().EnqueueAsync(entry, trigger, sequence, ct);
        }
    }
}
