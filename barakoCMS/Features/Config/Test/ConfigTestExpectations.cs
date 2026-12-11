using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// Checks what one case produced against what it expects. Every failure names the path of the expectation, what it
/// expected and what happened, and the text of each is cleaned and cut before it is kept.
/// </summary>
internal static class ConfigTestExpectations
{
    /// <summary>The most failures one case reports. A case that fails more than this says so in the last one.</summary>
    public const int MaxFailures = 20;

    private const int Shown = 300;

    /// <summary>Kinds of expectation a run of this version checks.</summary>
    public static readonly IReadOnlyList<string> RunKinds = ["emails", "none", "runs"];

    /// <summary>The kinds the case asks for that this version does not run, as <c>given.entries</c> and the like.</summary>
    public static IEnumerable<string> NotRunKinds(TestCaseBody body)
    {
        if (body.Given?.Entries is { Count: > 0 })
        {
            yield return "given.entries";
        }

        if (body.Expect?.Sms is { Count: > 0 })
        {
            yield return "expect.sms";
        }

        if (body.Expect?.Requests is { Count: > 0 })
        {
            yield return "expect.requests";
        }

        if (body.Expect?.Entries is { Count: > 0 })
        {
            yield return "expect.entries";
        }
    }

    public static List<CaseFailure> Check(TestCaseExpect? expect, IReadOnlyList<CapturedOutbound> captured, IReadOnlyList<WorkflowRun> runs)
    {
        expect ??= new TestCaseExpect();
        var failures = new List<CaseFailure>();
        CheckEmails(expect.Emails, captured.Where(c => c.Kind == "email").ToList(), failures);
        CheckNone(expect.None, captured, failures);
        CheckRuns(expect.Runs, runs, failures);
        CheckUnended(expect.Runs, runs, failures);
        CheckSkipped(expect.Skipped, runs, failures);
        return failures.Count <= MaxFailures
            ? failures
            : [.. failures.Take(MaxFailures - 1), new CaseFailure("failures", $"at most {MaxFailures - 1} listed", $"{failures.Count} in all")];
    }

    private static void CheckEmails(List<ExpectedEmail?>? expected, List<CapturedOutbound> actual, List<CaseFailure> failures)
    {
        if (expected is null)
        {
            return;
        }

        var wanted = expected.Where(e => e is not null).Select(e => e!).ToList();
        if (wanted.Count != actual.Count)
        {
            failures.Add(new CaseFailure("emails", Count(wanted.Count, "email"), Count(actual.Count, "email")));
        }

        var free = actual.ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            var match = free.FirstOrDefault(a => Mismatch(wanted[i], a) is null);
            if (match is not null)
            {
                free.Remove(match);
                continue;
            }

            if (free.Count == 0)
            {
                failures.Add(new CaseFailure($"emails[{i}]", Describe(wanted[i]), "no email left to match"));
                continue;
            }

            var closest = free.OrderBy(a => Mismatches(wanted[i], a)).First();
            var (field, want, got) = Mismatch(wanted[i], closest)!.Value;
            failures.Add(new CaseFailure($"emails[{i}].{field}", Text(want), Text(got)));
            free.Remove(closest);
        }
    }

    private static (string Field, string? Want, string? Got)? Mismatch(ExpectedEmail want, CapturedOutbound got)
    {
        var to = got.Fields.GetValueOrDefault("to");
        if (want.To is not null && !string.Equals(want.To, to, StringComparison.OrdinalIgnoreCase))
        {
            return ("to", want.To, to);
        }

        var subject = got.Fields.GetValueOrDefault("subject");
        if (want.Subject is not null && !string.Equals(want.Subject, subject, StringComparison.Ordinal))
        {
            return ("subject", want.Subject, subject);
        }

        var body = got.Fields.GetValueOrDefault("body");
        return want.BodyContains is not null && body?.Contains(want.BodyContains, StringComparison.Ordinal) != true
            ? ("bodyContains", want.BodyContains, body)
            : null;
    }

    private static int Mismatches(ExpectedEmail want, CapturedOutbound got) =>
        (want.To is not null && !string.Equals(want.To, got.Fields.GetValueOrDefault("to"), StringComparison.OrdinalIgnoreCase) ? 1 : 0)
        + (want.Subject is not null && !string.Equals(want.Subject, got.Fields.GetValueOrDefault("subject"), StringComparison.Ordinal) ? 1 : 0)
        + (want.BodyContains is not null && got.Fields.GetValueOrDefault("body")?.Contains(want.BodyContains, StringComparison.Ordinal) != true ? 1 : 0);

    private static string Describe(ExpectedEmail want) =>
        Text(string.Join(", ", new[]
        {
            want.To is null ? null : $"to {want.To}",
            want.Subject is null ? null : $"subject {want.Subject}",
            want.BodyContains is null ? null : $"body containing {want.BodyContains}",
        }.Where(p => p is not null))) ?? "an email";

    private static void CheckNone(List<string?>? kinds, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures)
    {
        foreach (var kind in kinds?.Where(k => k is not null).Select(k => k!).Distinct(StringComparer.Ordinal) ?? [])
        {
            var sent = captured.Count(c => c.Kind == KindOf(kind));
            if (sent > 0)
            {
                failures.Add(new CaseFailure($"none.{Text(kind)}", "none sent", $"{sent} sent"));
            }
        }
    }

    /// <summary>The capture's kinds that each name in <c>expect.none</c> covers.</summary>
    private static string KindOf(string kind) => kind switch
    {
        "emails" => "email",
        "sms" => "sms",
        _ => "request",
    };

    private static void CheckRuns(List<ExpectedRun?>? expected, IReadOnlyList<WorkflowRun> runs, List<CaseFailure> failures)
    {
        var index = 0;
        foreach (var want in expected ?? [])
        {
            var path = $"runs[{index++}]";
            if (want is null)
            {
                continue;
            }

            var named = runs.Where(r => string.Equals(r.WorkflowName, want.Workflow, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0)
            {
                failures.Add(new CaseFailure(path, $"a run of {Text(want.Workflow)}", runs.Count == 0 ? "no run" : $"runs of {Text(string.Join(", ", runs.Select(r => r.WorkflowName).Distinct()))}"));
            }
            else if (want.Status is not null && !named.Any(r => string.Equals(r.Status.ToString(), want.Status, StringComparison.OrdinalIgnoreCase)))
            {
                failures.Add(new CaseFailure($"{path}.status", Text(want.Status), string.Join(", ", named.Select(r => r.Status.ToString()).Distinct())));
            }
        }
    }

    /// <summary>
    /// A run the case started that did not end well fails the case, unless <c>expect.runs</c> names that workflow with the
    /// status the run is in: one that ended Failed or PartiallyFailed, and one left Parked (a wait, a decision or a
    /// callback, which a test run never answers). Otherwise a case that expects nothing to be sent would pass because its
    /// workflow broke, or stopped, before it sent anything.
    /// </summary>
    private static void CheckUnended(List<ExpectedRun?>? expected, IReadOnlyList<WorkflowRun> runs, List<CaseFailure> failures)
    {
        foreach (var run in runs.Where(r => r.Status is RunStatus.Failed or RunStatus.PartiallyFailed or RunStatus.Parked))
        {
            var named = (expected ?? []).Any(e => e is not null
                && string.Equals(e.Workflow, run.WorkflowName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Status, run.Status.ToString(), StringComparison.OrdinalIgnoreCase));
            if (!named)
            {
                var parked = run.Status == RunStatus.Parked;
                failures.Add(new CaseFailure(
                    $"{(parked ? "parked" : "failed")}.{Text(run.WorkflowName)}",
                    parked
                        ? "the run to end, or expect.runs to name it with the status Parked"
                        : "the run to end without a failed step, or expect.runs to name it with the status it ended in",
                    FailedAt(run)));
            }
        }
    }

    /// <summary>The run's status and the first step that did not end well or is waiting, with why, and when the test tenant is why.</summary>
    private static string FailedAt(WorkflowRun run)
    {
        var steps = run.Actions.OrderBy(a => a.Ordinal).ToList();
        var index = steps.FindIndex(a => a.Status is AttemptStatus.Failed or AttemptStatus.Unknown or AttemptStatus.Parked);
        if (index < 0)
        {
            return $"{run.Status}, with no step that failed";
        }

        var step = steps[index];
        if (step.Status == AttemptStatus.Parked)
        {
            return $"{run.Status}: step {index + 1} ({Text(step.ActionType)}) is waiting for {WaitingFor(step)}, and a test run answers no wait";
        }

        var reason = Text(step.Error) is { Length: > 0 } text ? text : "no reason was recorded";
        return $"{run.Status}: step {index + 1} ({Text(step.ActionType)}) {step.Status}: {reason}{MissingFromTestTenant(step)}";
    }

    private static string WaitingFor(WorkflowActionAttempt step) => step.Wait?.Kind switch
    {
        null => "something",
        WorkflowWait.CallbackKind => "a callback",
        barakoCMS.Features.Workflows.Decisions.DecisionTasks.Kind => "a decision",
        var kind => $"a wait ({Text(kind)})",
    };

    /// <summary>
    /// Why a case cannot be judged when a step of a workflow it fired failed for want of something the real tenant has and
    /// the test tenant does not: a request definition or an email template. Null when nothing like it happened. The case
    /// is then not run, whatever <c>expect.runs</c> says, since a result would be about the test tenant and not about the
    /// configuration.
    /// </summary>
    public static string? LackedByTestTenant(IReadOnlyList<WorkflowRun> runs)
    {
        foreach (var run in runs)
        {
            var steps = run.Actions.OrderBy(a => a.Ordinal).ToList();
            var index = steps.FindIndex(a => a.Status is AttemptStatus.Failed or AttemptStatus.Unknown && MissingFromTestTenant(a).Length > 0);
            if (index >= 0)
            {
                var step = steps[index];
                return $"Workflow '{Text(run.WorkflowName)}' step {index + 1} ({Text(step.ActionType)}) failed: {Text(step.Error)}{MissingFromTestTenant(step)}";
            }
        }

        return null;
    }

    /// <summary>A sentence for a step that failed because the test tenant lacks what the real tenant has, and which skipped section carries it.</summary>
    private static string MissingFromTestTenant(WorkflowActionAttempt step) => step.Error switch
    {
        { } error when error.StartsWith("No request definition with the slug", StringComparison.Ordinal) =>
            " The test tenant holds no requests: they are not part of a configuration document, so no section carries them.",
        { } error when error.StartsWith("No email template", StringComparison.Ordinal) =>
            " The test tenant holds no email templates: they are entries, and the contents section is not applied in a test.",
        _ => string.Empty,
    };

    /// <summary>
    /// A step the run did not run because its action does not say it is safe in a test is a failure unless the case lists
    /// the action under <c>expect.skipped</c>: otherwise a case would pass for work it never ran.
    /// </summary>
    private static void CheckSkipped(List<string?>? allowed, IReadOnlyList<WorkflowRun> runs, List<CaseFailure> failures)
    {
        var listed = (allowed ?? []).Where(a => a is not null).Select(a => a!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var type in runs.SelectMany(r => r.Actions).Where(a => a.SkippedInTest).Select(a => a.ActionType).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!listed.Contains(type))
            {
                failures.Add(new CaseFailure($"skipped.{Text(type)}", "run in the test, or listed under expect.skipped", "skipped in the test"));
            }
        }
    }

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    private static string? Text(string? text) => ConfigTestText.Clean(text, Shown);
}
