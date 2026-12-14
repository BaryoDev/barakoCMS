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
        ConfigTestKinds kinds, TestCaseExpect? expect, ConfigTestJudgement judgement, TimeSpan timeout, Microsoft.Extensions.Logging.ILogger logger,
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
                var differences = await Bounded(token => kind.JudgeAsync(judgement, value, token), timeout, ct);
                if (differences is null)
                {
                    failures.Add(new CaseFailure(path, "the module's check to answer", NoAnswer));
                    continue;
                }

                failures.AddRange(differences.Where(d => d is not null).Take(MaxDifferences).Select(d => new CaseFailure(
                    path + Clean(d.Path, 100), Clean(d.Expected, Shown), Clean(d.Actual, Shown))));
            }
            catch (TimeoutException)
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
        ScratchScope scope, string name, IConfigTestEvent kind, TestCaseWhen when, Dictionary<string, Guid> ids,
        ConfigTestOptions limits, TimeSpan timeout, Microsoft.Extensions.Logging.ILogger logger, CancellationToken ct)
    {
        var context = new EventContext(scope, name, FieldsOf(when), ids, limits);
        try
        {
            var why = await Bounded(async token => await kind.RaiseAsync(context, token), timeout, ct);
            return why is null ? null : new CaseFailure("when", $"the event {Clean(name, 120)} raised", Clean(why, Shown));
        }
        catch (TimeoutException)
        {
            return new CaseFailure("when", $"the event {Clean(name, 120)} raised", TimedOut);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("A module's config test event {Kind} threw {ExceptionType}", Clean(name, 120), ex.GetType().Name);
            return new CaseFailure("when", $"the event {Clean(name, 120)} raised", Threw);
        }
    }

    /// <summary>
    /// Waits for <paramref name="work"/> for at most <paramref name="timeout"/>, and stops waiting then even for work that ignores its
    /// token. A timeout is a <see cref="TimeoutException"/>. The caller's own token ending the wait is an <see cref="OperationCanceledException"/>.
    /// </summary>
    private static async Task<T> Bounded<T>(Func<CancellationToken, Task<T>> work, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            return await work(limit.Token).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private static string? Clean(string? text, int max = Shown) => ConfigTestText.Clean(text, max);

    /// <summary>What an event may do: save and queue in the scratch tenant, and record in its capture. Built only for a scratch tenant's scope.</summary>
    private sealed class EventContext : IConfigTestEventContext
    {
        private readonly ScratchScope _scope;
        private readonly string _prefix;
        private readonly Dictionary<string, Guid> _ids;
        private readonly ConfigTestOptions _limits;
        private int _queued;

        public EventContext(ScratchScope scope, string name, JsonElement fields, Dictionary<string, Guid> ids, ConfigTestOptions limits)
        {
            ConfigTestEntries.RequireScratch(scope);
            _scope = scope;
            var dot = name.IndexOf('.');
            _prefix = dot < 0 ? name + "." : name[..(dot + 1)];
            Fields = fields;
            _ids = ids;
            _limits = limits;
        }

        public JsonElement Fields { get; }

        public Guid? EntryId(string name) => _ids.TryGetValue(name, out var id) ? id : null;

        public async Task<ConfigTestSaveResult> SaveEntryAsync(
            string name, string type, IReadOnlyDictionary<string, object?> data, CancellationToken ct)
        {
            if (!TestCaseRules.IsKey(name) || _ids.ContainsKey(name))
            {
                return new ConfigTestSaveResult(null, "the name is not a ref, or the case already uses it");
            }

            if (_ids.Count >= _limits.MaxEntriesPerCase)
            {
                return new ConfigTestSaveResult(null, $"a case holds at most {_limits.MaxEntriesPerCase} entries");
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

            _ids[name] = saved.Id;
            return new ConfigTestSaveResult(saved.Id, null);
        }

        public async Task QueueWorkflowsAsync(Guid entryId, string trigger, CancellationToken ct)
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

        public bool Record(string kind, IReadOnlyDictionary<string, string?> fields) =>
            kind.StartsWith(_prefix, StringComparison.Ordinal)
            && _scope.Services.GetRequiredService<IOutboundCapture>().Record(kind, fields);
    }
}
