using barakoCMS.Features.Requests;
using barakoCMS.Features.Screens;
using barakoCMS.Infrastructure;
using barakoCMS.Models;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// What a case is held to once it is read: its names are well formed, and the content types,
/// workflows and lifecycle states it names exist. A request it names is only noted when the tenant
/// lacks it, since no config section carries requests. Every refusal names the case and the field.
/// </summary>
internal sealed class TestCaseRules
{
    private const int MaxErrorsPerCase = 10;

    private const int TextLength = 200;

    private const int SkippedLength = 100;

    private const int MaxSkipped = 50;

    /// <summary>The events a case may have. A server that knows more kinds lists them here.</summary>
    internal static readonly IReadOnlyList<string> Events = ["save"];

    /// <summary>The kinds of outbound message a case may say were not sent.</summary>
    internal static readonly IReadOnlyList<string> NoneKinds = ["emails", "sms", "requests"];

    private readonly string _key;
    private readonly string _shown;
    private readonly TestCaseLookups _lookups;
    private readonly ConfigTestOptions _options;
    private readonly List<string> _errors = [];

    /// <summary>The type of each ref the case gives, or creates in its event.</summary>
    private readonly Dictionary<string, string> _refs = new(StringComparer.Ordinal);

    private TestCaseRules(string key, TestCaseLookups lookups, ConfigTestOptions options)
    {
        _key = key;
        _shown = ScreenShape.Quote(key);
        _lookups = lookups;
        _options = options;
    }

    /// <summary>Whether <paramref name="key"/> can name a case, or a ref inside one.</summary>
    public static bool IsKey(string? key) =>
        key is not null && key.Length <= ConfigTestOptions.MaxKeyLength && Slugs.IsValid(key);

    private static string KeyMessage =>
        $"the key is lowercase letters, digits and hyphens, 1 to {ConfigTestOptions.MaxKeyLength} characters, from a letter or digit.";

    private const string RequestSlugMessage = "has to name a request by its slug: lowercase letters, digits and hyphens.";

    /// <summary>
    /// The requests a case names that the tenant does not have, or has deleted. A request is
    /// not part of a config document, so a case may name one a tenant lacks, and the run of the case
    /// is what fails it. The names are not checked for shape here, which <see cref="Check"/> does.
    /// </summary>
    public static IEnumerable<string> MissingRequests(TestCaseBody body, TestCaseLookups lookups) =>
        (body.Given?.Responses?.Keys ?? Enumerable.Empty<string>())
            .Concat((body.Expect?.Requests ?? []).Select(r => r?.Request))
            .Where(s => s is not null && Slugs.IsValid(s) && !lookups.HasRequest(s))
            .Select(s => s!)
            .Distinct(StringComparer.Ordinal);

    /// <summary>The note for one request of <see cref="MissingRequests"/>.</summary>
    public static string MissingRequestNote(string key, string slug) =>
        $"'{ScreenShape.Quote(key)}': the request '{slug}' is not in this tenant, or it is deleted. The case fails when it is run.";

    private static string RefMessage =>
        $"a ref is lowercase letters, digits and hyphens, 1 to {ConfigTestOptions.MaxKeyLength} characters, from a letter or digit.";

    /// <summary>Every way <paramref name="body"/> breaks the rules, as sentences that start with the case's key. Empty when none.</summary>
    public static List<string> Check(string key, TestCaseBody body, TestCaseLookups lookups, ConfigTestOptions options)
    {
        var rules = new TestCaseRules(key, lookups, options);
        rules.CheckKey();
        rules.CheckDescription(body.Description);
        rules.CheckGiven(body.Given);
        rules.CheckWhen(body.When);
        rules.CheckExpect(body.Expect);
        return rules._errors;
    }

    private void Add(string field, string message)
    {
        if (_errors.Count < MaxErrorsPerCase)
        {
            _errors.Add($"'{_shown}': {field}: {message}");
        }
    }

    private void CheckKey()
    {
        if (!IsKey(_key))
        {
            Add("key", KeyMessage);
        }
    }

    private void CheckDescription(string? description)
    {
        CheckText("description", description);
    }

    private void CheckGiven(TestCaseGiven? given)
    {
        if (given is null)
        {
            return;
        }

        var entries = given.Entries ?? [];
        if (entries.Count > _options.MaxEntriesPerCase)
        {
            Add("given.entries", $"a case gives at most {_options.MaxEntriesPerCase} entries, and this one gives {entries.Count}.");
            NoteRefs(entries);
            return;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            CheckGivenEntry(entries[i], $"given.entries[{i}]");
        }

        if (given.Responses is { } responses)
        {
            foreach (var (slug, response) in responses)
            {
                CheckResponse(slug, response);
            }
        }
    }

    /// <summary>Takes the refs of entries that are not checked, so the parts that name them do not add errors of their own.</summary>
    private void NoteRefs(List<TestCaseEntry?> entries)
    {
        foreach (var entry in entries)
        {
            if (entry?.Ref is { } name && IsKey(name))
            {
                _refs.TryAdd(name, string.Empty);
            }
        }
    }

    private void CheckGivenEntry(TestCaseEntry? entry, string path)
    {
        if (entry is null)
        {
            Add(path, "is empty.");
            return;
        }

        var type = ResolveType(entry.Type, $"{path}.type");
        if (entry.Ref is null || !IsKey(entry.Ref))
        {
            Add($"{path}.ref", $"has to name the entry. {RefMessage}");
        }
        else if (!_refs.TryAdd(entry.Ref, type?.Name ?? string.Empty))
        {
            Add($"{path}.ref", $"'{entry.Ref}' is given twice in this case.");
        }

        CheckState(type, entry.State, $"{path}.state");
        CheckStatus(entry.Status, $"{path}.status");
        CheckData(entry.Data, $"{path}.data");
    }

    /// <summary>A number the store cannot write back, or a blank name, anywhere in a bag of data.</summary>
    private void CheckData(Dictionary<string, object>? data, string path)
    {
        foreach (var (name, value) in data ?? [])
        {
            var field = $"{path}.{ScreenShape.Quote(name)}";
            if (string.IsNullOrWhiteSpace(name))
            {
                Add(path, "has a blank field name.");
            }

            CheckDataValue(value, field);
        }
    }

    private void CheckDataValue(object? value, string field)
    {
        switch (value)
        {
            case double d when !double.IsFinite(d):
                Add(field, "is a number too large to store.");
                break;
            case Dictionary<string, object> map:
                CheckData(map, field);
                break;
            case List<object> list:
                for (var i = 0; i < list.Count; i++)
                {
                    CheckDataValue(list[i], $"{field}[{i}]");
                }

                break;
        }
    }

    private void CheckResponse(string slug, TestCaseResponse? response)
    {
        var path = $"given.responses.{ScreenShape.Quote(slug)}";
        if (!Slugs.IsValid(slug))
        {
            Add(path, RequestSlugMessage);
        }

        if (response?.Status is not { } status || status < 100 || status > 599)
        {
            Add($"{path}.status", "is required, and is an HTTP status from 100 to 599.");
        }
    }

    private void CheckWhen(TestCaseWhen? when)
    {
        if (when is null)
        {
            Add("when", "is required. A case needs the event it is about.");
            return;
        }

        if (when.Event is null || !Events.Contains(when.Event, StringComparer.Ordinal))
        {
            Add("when.event", $"'{ScreenShape.Quote(when.Event)}' is not an event this server knows. Known events: {string.Join(", ", Events)}.");
        }

        if (when.Entry is null || !IsKey(when.Entry))
        {
            Add("when.entry", $"has to name the entry the event is about. {RefMessage}");
        }
        else if (_refs.ContainsKey(when.Entry))
        {
            if (when.Type is not null)
            {
                Add("when.type", $"'{when.Entry}' is given above and has its type already. Leave type out.");
            }
        }
        else if (ResolveType(when.Type, "when.type") is { } created)
        {
            _refs[when.Entry] = created.Name;
        }

        CheckData(when.Data, "when.data");
    }

    private void CheckExpect(TestCaseExpect? expect)
    {
        if (expect is null || !Expects(expect))
        {
            Add("expect", "has to expect something: emails, sms, requests, entries, runs or none.");
            return;
        }

        CheckEmails(expect.Emails);
        CheckSms(expect.Sms);
        CheckRequests(expect.Requests);
        CheckEntries(expect.Entries);
        CheckRuns(expect.Runs);
        CheckNone(expect);
        CheckSkipped(expect.Skipped);
    }

    private static bool Expects(TestCaseExpect expect) =>
        expect.Emails is { Count: > 0 } || expect.Sms is { Count: > 0 } || expect.Requests is { Count: > 0 }
        || expect.Entries is { Count: > 0 } || expect.Runs is { Count: > 0 } || expect.None is { Count: > 0 };

    private void CheckEmails(List<ExpectedEmail?>? emails)
    {
        for (var i = 0; i < (emails?.Count ?? 0); i++)
        {
            var path = $"expect.emails[{i}]";
            if (emails![i] is not { } expected)
            {
                Add(path, "is empty.");
                continue;
            }

            CheckMatch(path, ("to", expected.To), ("subject", expected.Subject), ("bodyContains", expected.BodyContains));
        }
    }

    private void CheckSms(List<ExpectedSms?>? messages)
    {
        for (var i = 0; i < (messages?.Count ?? 0); i++)
        {
            var path = $"expect.sms[{i}]";
            if (messages![i] is not { } expected)
            {
                Add(path, "is empty.");
                continue;
            }

            CheckMatch(path, ("to", expected.To), ("bodyContains", expected.BodyContains));
        }
    }

    /// <summary>What a message is matched on: each part that is given is plain text, and at least one is given.</summary>
    private void CheckMatch(string path, params (string Field, string? Value)[] parts)
    {
        if (parts.All(p => p.Value is null))
        {
            Add(path, $"has to say what to match: {string.Join(", ", parts.Select(p => p.Field))}.");
        }

        foreach (var (field, value) in parts)
        {
            CheckText($"{path}.{field}", value);
        }
    }

    private void CheckText(string field, string? value)
    {
        if (value is not null && !ScreenShape.IsPlainText(value, TextLength))
        {
            Add(field, $"has to be 1 to {TextLength} characters with no control or format characters.");
        }
    }

    private void CheckRequests(List<ExpectedRequest?>? requests)
    {
        for (var i = 0; i < (requests?.Count ?? 0); i++)
        {
            var path = $"expect.requests[{i}]";
            if (requests![i] is not { } expected)
            {
                Add(path, "is empty.");
                continue;
            }

            if (expected.Request is null || !Slugs.IsValid(expected.Request))
            {
                Add($"{path}.request", RequestSlugMessage);
            }

            if (expected.Method is not null && !RequestRules.Methods.Contains(expected.Method.ToUpperInvariant()))
            {
                Add($"{path}.method", $"has to be one of: {string.Join(", ", RequestRules.Methods)}.");
            }

            CheckText($"{path}.bodyContains", expected.BodyContains);
        }
    }

    private void CheckEntries(List<ExpectedEntry?>? entries)
    {
        for (var i = 0; i < (entries?.Count ?? 0); i++)
        {
            var path = $"expect.entries[{i}]";
            if (entries![i] is not { } expected)
            {
                Add(path, "is empty.");
                continue;
            }

            if (expected.Ref is null || !_refs.TryGetValue(expected.Ref, out var typeName))
            {
                Add($"{path}.ref", $"'{ScreenShape.Quote(expected.Ref)}' is not an entry this case gives or creates.");
                continue;
            }

            if (expected.State is null && expected.Status is null)
            {
                Add(path, "has to say what to match besides the ref: state or status.");
            }

            CheckState(_lookups.Type(typeName), expected.State, $"{path}.state");
            CheckStatus(expected.Status, $"{path}.status");
        }
    }

    private void CheckRuns(List<ExpectedRun?>? runs)
    {
        for (var i = 0; i < (runs?.Count ?? 0); i++)
        {
            var path = $"expect.runs[{i}]";
            if (runs![i] is not { } expected)
            {
                Add(path, "is empty.");
                continue;
            }

            if (expected.Workflow is null || !_lookups.HasWorkflow(expected.Workflow))
            {
                Add($"{path}.workflow", $"no workflow named '{ScreenShape.Quote(expected.Workflow)}' exists in this document or this tenant.");
            }

            if (expected.Status is not null && !IsName<RunStatus>(expected.Status))
            {
                Add($"{path}.status", $"has to be one of: {string.Join(", ", Enum.GetNames<RunStatus>())}.");
            }
        }
    }

    private void CheckNone(TestCaseExpect expect)
    {
        foreach (var kind in expect.None ?? [])
        {
            if (kind is null || !NoneKinds.Contains(kind, StringComparer.Ordinal))
            {
                Add("expect.none", $"'{ScreenShape.Quote(kind)}' is not a kind of message. Known kinds: {string.Join(", ", NoneKinds)}.");
            }
            else if (Lists(expect, kind))
            {
                Add("expect.none", $"'{kind}' is under none and also listed under {kind}.");
            }
        }
    }

    private static bool Lists(TestCaseExpect expect, string kind) => kind switch
    {
        "emails" => expect.Emails is { Count: > 0 },
        "sms" => expect.Sms is { Count: > 0 },
        _ => expect.Requests is { Count: > 0 },
    };

    private void CheckSkipped(List<string?>? skipped)
    {
        if (skipped is null)
        {
            return;
        }

        if (skipped.Count > MaxSkipped)
        {
            Add("expect.skipped", $"a case lists at most {MaxSkipped} skipped actions.");
            return;
        }

        if (skipped.Any(s => !ScreenShape.IsPlainText(s, SkippedLength)))
        {
            Add("expect.skipped", $"each is the name of an action, 1 to {SkippedLength} characters with no control or format characters.");
        }
        else if (skipped.Select(s => s!.Trim()).Distinct(StringComparer.Ordinal).Count() != skipped.Count)
        {
            Add("expect.skipped", "names an action twice.");
        }
    }

    private ContentTypeDefinition? ResolveType(string? name, string field)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            Add(field, "is required. Name a content type.");
            return null;
        }

        var type = _lookups.Type(name);
        if (type is null)
        {
            Add(field, $"no content type named '{ScreenShape.Quote(name)}' exists in this document or this tenant.");
        }

        return type;
    }

    private void CheckState(ContentTypeDefinition? type, string? state, string field)
    {
        if (state is null || type is null)
        {
            return;
        }

        if (type.Lifecycle is not { } lifecycle || !lifecycle.States.Contains(state, StringComparer.Ordinal))
        {
            Add(field, $"'{ScreenShape.Quote(state)}' is not a lifecycle state of '{type.Name}'.");
        }
    }

    private void CheckStatus(string? status, string field)
    {
        if (status is not null && !IsName<ContentStatus>(status))
        {
            Add(field, $"has to be one of: {string.Join(", ", Enum.GetNames<ContentStatus>())}.");
        }
    }

    /// <summary>True when <paramref name="value"/> is the name of a member of <typeparamref name="T"/>, ignoring case. A number is not a name.</summary>
    internal static bool IsName<T>(string value) where T : struct, Enum =>
        Enum.GetNames<T>().Contains(value, StringComparer.OrdinalIgnoreCase);
}
