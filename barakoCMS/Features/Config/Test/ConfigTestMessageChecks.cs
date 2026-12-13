using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;

namespace barakoCMS.Features.Config.Test;

/// <summary>One part of an expected message that the captured one does not match.</summary>
internal readonly record struct MessageDifference(string Field, string? Want, string? Got);

/// <summary>
/// Checks a list of expected emails, texts or requests against what the capture kept for the case. Each list has to
/// match what was sent in any order, and the count has to match: an extra message fails the case. Every failure names the
/// path of the expectation, what it expected and what was sent, and only what the capture kept for this run is read.
/// </summary>
internal static class ConfigTestMessageChecks
{
    private const int Shown = 300;

    public static void CheckEmails(List<ExpectedEmail?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("emails", ("email", "emails"), "email", expected, captured, EmailDifferences, Describe, failures);

    public static void CheckSms(List<ExpectedSms?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("sms", ("sms", "sms"), "sms", expected, captured, SmsDifferences, Describe, failures);

    public static void CheckRequests(List<ExpectedRequest?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("requests", ("request", "requests"), "request", expected, captured, RequestDifferences, Describe, failures);

    public static void CheckCreated(List<ExpectedCreated?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("created", ("entry", "entries"), ConfigTestEffects.CreatedKind, expected, captured, CreatedDifferences, Describe, failures);

    public static void CheckPublished(List<ExpectedPublished?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("published", ("message", "messages"), ConfigTestEffects.PublishedKind, expected, captured, PublishedDifferences, Describe, failures);

    public static void CheckBuilds(List<ExpectedBuild?>? expected, IReadOnlyList<CapturedOutbound> captured, List<CaseFailure> failures) =>
        Check("builds", ("build", "builds"), ConfigTestEffects.BuildKind, expected, captured, BuildDifferences, Describe, failures);

    private static void Check<TWant>(
        string path, (string One, string Many) noun, string kind, List<TWant?>? expected, IReadOnlyList<CapturedOutbound> captured,
        Func<TWant, CapturedOutbound, List<MessageDifference>> differences, Func<TWant, string?> describe, List<CaseFailure> failures)
        where TWant : class
    {
        if (expected is null)
        {
            return;
        }

        var actual = captured.Where(c => c.Kind == kind).ToList();
        var wanted = expected.Where(e => e is not null).Select(e => e!).ToList();
        if (wanted.Count != actual.Count)
        {
            failures.Add(new CaseFailure(path, Count(wanted.Count, noun), Count(actual.Count, noun)));
        }

        var free = actual.ToList();
        for (var i = 0; i < wanted.Count; i++)
        {
            var match = free.FirstOrDefault(a => differences(wanted[i], a).Count == 0);
            if (match is not null)
            {
                free.Remove(match);
                continue;
            }

            if (free.Count == 0)
            {
                failures.Add(new CaseFailure($"{path}[{i}]", Text(describe(wanted[i])), $"no {noun.One} left to match"));
                continue;
            }

            var closest = free.OrderBy(a => differences(wanted[i], a).Count).First();
            var first = differences(wanted[i], closest)[0];
            failures.Add(new CaseFailure($"{path}[{i}].{first.Field}", Text(first.Want), Text(first.Got)));
            free.Remove(closest);
        }
    }

    private static List<MessageDifference> EmailDifferences(ExpectedEmail want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "to", want.To, got.Fields.GetValueOrDefault("to"), StringComparison.OrdinalIgnoreCase);
        Same(found, "subject", want.Subject, got.Fields.GetValueOrDefault("subject"), StringComparison.Ordinal);
        Holds(found, "bodyContains", want.BodyContains, got.Fields.GetValueOrDefault("body"));
        return found;
    }

    private static List<MessageDifference> SmsDifferences(ExpectedSms want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "to", want.To, got.Fields.GetValueOrDefault("to"), StringComparison.OrdinalIgnoreCase);
        Holds(found, "bodyContains", want.BodyContains, got.Fields.GetValueOrDefault("message"));
        return found;
    }

    private static List<MessageDifference> RequestDifferences(ExpectedRequest want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "request", want.Request, got.Fields.GetValueOrDefault("request"), StringComparison.Ordinal);
        Same(found, "method", want.Method, got.Fields.GetValueOrDefault("method"), StringComparison.OrdinalIgnoreCase);
        Holds(found, "bodyContains", want.BodyContains, got.Fields.GetValueOrDefault("body"));
        return found;
    }

    private static List<MessageDifference> CreatedDifferences(ExpectedCreated want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "type", want.Type, got.Fields.GetValueOrDefault("type"), StringComparison.OrdinalIgnoreCase);
        foreach (var (name, value) in want.Data ?? [])
        {
            var wanted = ConfigTestEffects.PlainText(value);
            var held = got.Fields.GetValueOrDefault("data." + name);
            if (!ConfigTestEffects.SameValue(wanted, held))
            {
                found.Add(new MessageDifference($"data.{name}", wanted, held));
            }
        }

        return found;
    }

    private static List<MessageDifference> PublishedDifferences(ExpectedPublished want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "topic", want.Topic, got.Fields.GetValueOrDefault("topic"), StringComparison.Ordinal);
        Same(found, "messageType", want.MessageType, got.Fields.GetValueOrDefault("messageType"), StringComparison.Ordinal);
        Holds(found, "bodyContains", want.BodyContains, got.Fields.GetValueOrDefault("body"));
        return found;
    }

    /// <summary>A build is matched on its preset and a part of its address, and a difference names the host of the address and never the rest of it.</summary>
    private static List<MessageDifference> BuildDifferences(ExpectedBuild want, CapturedOutbound got)
    {
        var found = new List<MessageDifference>();
        Same(found, "preset", want.Preset, got.Fields.GetValueOrDefault("preset"), StringComparison.OrdinalIgnoreCase);
        if (want.UrlContains is not null && got.Fields.GetValueOrDefault("url")?.Contains(want.UrlContains, StringComparison.Ordinal) != true)
        {
            found.Add(new MessageDifference("urlContains", want.UrlContains, got.Fields.GetValueOrDefault("host")));
        }

        return found;
    }

    /// <summary>A part that is given has to equal what was sent.</summary>
    private static void Same(List<MessageDifference> found, string field, string? want, string? got, StringComparison comparison)
    {
        if (want is not null && !string.Equals(want, got, comparison))
        {
            found.Add(new MessageDifference(field, want, got));
        }
    }

    /// <summary>A part that is given has to be a plain substring of what was sent.</summary>
    private static void Holds(List<MessageDifference> found, string field, string? want, string? got)
    {
        if (want is not null && got?.Contains(want, StringComparison.Ordinal) != true)
        {
            found.Add(new MessageDifference(field, want, got));
        }
    }

    private static string? Describe(ExpectedEmail want) =>
        Join("an email", ("to", want.To), ("subject", want.Subject), ("body containing", want.BodyContains));

    private static string? Describe(ExpectedSms want) =>
        Join("a text", ("to", want.To), ("body containing", want.BodyContains));

    private static string? Describe(ExpectedRequest want) =>
        Join("a request", ("request", want.Request), ("method", want.Method), ("body containing", want.BodyContains));

    private static string? Describe(ExpectedCreated want) =>
        Join("an entry", ("type", want.Type), ("data", want.Data is { Count: > 0 } ? string.Join(", ", want.Data.Keys) : null));

    private static string? Describe(ExpectedPublished want) =>
        Join("a message", ("topic", want.Topic), ("message type", want.MessageType), ("body containing", want.BodyContains));

    private static string? Describe(ExpectedBuild want) =>
        Join("a build", ("preset", want.Preset), ("address containing", want.UrlContains));

    /// <summary>The parts that are given, as words, or <paramref name="fallback"/> when none is.</summary>
    private static string Join(string fallback, params (string Name, string? Value)[] parts) =>
        string.Join(", ", parts.Where(p => p.Value is not null).Select(p => $"{p.Name} {p.Value}")) is { Length: > 0 } text ? text : fallback;

    private static string Count(int count, (string One, string Many) noun) => $"{count} {(count == 1 ? noun.One : noun.Many)}";

    private static string? Text(string? text) => ConfigTestText.Clean(text, Shown);
}
