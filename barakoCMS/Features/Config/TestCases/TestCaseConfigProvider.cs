using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.TestCases;

/// <summary>
/// The <c>tests</c> section: the test cases of the tenant, each under its key.
/// </summary>
/// <remarks>
/// <para>
/// A case is configuration that says what the configured system should do. This section stores,
/// checks and exports cases, and nothing runs them. A case acts as the system actor, so it names no
/// user, and it has room for the module actions it lets be skipped.
/// </para>
/// <para>
/// A case is read strictly and checked against the tenant as the sections before this one leave it,
/// so it may name a content type or a workflow the same document creates. A request is not part of
/// a config document, so a case may name one the tenant lacks: the plan notes it and the run of the
/// case fails it. The section runs last. It
/// is not applied when a document leaves it out, and a case the document leaves out of a section it
/// does carry is removed, destructively, as for the other sections.
/// </para>
/// </remarks>
internal sealed class TestCaseConfigProvider(IDocumentSession session, IConfiguration configuration, Test.ConfigTestKinds? kinds = null) : IConfigProvider
{
    public const string SectionName = "tests";

    private const int MaxNotes = 50;

    public string Section => SectionName;

    public int Order => 1000;

    public string ReadCapability => SystemCapabilities.ManageConfig;

    public string WriteCapability => SystemCapabilities.ManageConfig;

    public async Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken ct)
    {
        var stored = await session.Query<ConfigTestCase>().ToListAsync(ct);

        return stored.Count == 0
            ? null
            : new ConfigSectionExport
            {
                Documents = stored.ToDictionary(c => c.Key, c => ConfigJson.ToElement(c.Body), StringComparer.Ordinal),
            };
    }

    public async Task<ConfigSectionPlan> PlanAsync(
        IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken ct)
    {
        var options = ConfigTestOptions.From(configuration);
        var errors = new List<string>();
        if (desired.Count > options.MaxCasesStored)
        {
            errors.Add($"'{SectionName}' holds {desired.Count} cases, and a tenant holds at most {options.MaxCasesStored} "
                       + $"({ConfigTestOptions.MaxCasesStoredKey}).");
            return new ConfigSectionPlan { Section = Section, Errors = errors };
        }

        var read = new SortedDictionary<string, TestCaseBody>(StringComparer.Ordinal);
        foreach (var (key, document) in desired)
        {
            if (TestCaseReader.Read(key, document, errors, keepModuleKeys: true) is { } body)
            {
                read[key] = body;
            }
        }

        var lookups = await TestCaseLookups.LoadAsync(session, read.Values, ct);
        var valid = new List<string>();
        var notes = new PlanNotes(MaxNotes, left => $"{left} more missing requests or saved queries are not listed.");
        foreach (var (key, body) in read)
        {
            var problems = TestCaseRules.Check(key, body, lookups, options, kinds);
            errors.AddRange(problems);
            if (problems.Count == 0)
            {
                valid.Add(key);
                foreach (var slug in TestCaseRules.MissingRequests(body, lookups))
                {
                    notes.Add(() => TestCaseRules.MissingRequestNote(key, slug));
                }

                foreach (var slug in TestCaseRules.MissingQueries(body, lookups))
                {
                    notes.Add(() => TestCaseRules.MissingQueryNote(key, slug));
                }
            }
        }

        var changes = Changes(valid, read, desired, await StoredAsync(ct));
        return new ConfigSectionPlan { Section = Section, Changes = changes, Errors = errors, Notes = notes.Lines() };
    }

    public async Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken ct)
    {
        var errors = new List<string>();
        var stored = await StoredAsync(ct);

        foreach (var change in plan.Changes)
        {
            stored.TryGetValue(change.Key, out var current);
            if (change.Desired is not { } document)
            {
                if (current is not null)
                {
                    session.Delete(current);
                }

                continue;
            }

            if (TestCaseReader.Read(change.Key, document, errors, keepModuleKeys: true) is { } body)
            {
                session.Store(new ConfigTestCase
                {
                    Id = current?.Id ?? Guid.NewGuid(), Key = change.Key, Body = Normalised(body), UpdatedAt = DateTime.UtcNow,
                });
            }
        }

        return errors;
    }

    private async Task<Dictionary<string, ConfigTestCase>> StoredAsync(CancellationToken ct) =>
        (await session.Query<ConfigTestCase>().ToListAsync(ct)).ToDictionary(c => c.Key, StringComparer.Ordinal);

    private static List<ConfigChange> Changes(
        List<string> valid, IReadOnlyDictionary<string, TestCaseBody> read,
        IReadOnlyDictionary<string, JsonElement> desired, Dictionary<string, ConfigTestCase> stored)
    {
        var changes = new List<ConfigChange>();
        foreach (var key in valid)
        {
            var body = Normalised(read[key]);
            if (!stored.TryGetValue(key, out var current))
            {
                changes.Add(new ConfigChange
                {
                    Key = key, Kind = ConfigChangeKind.Create, Desired = desired[key], Summary = $"create test case '{key}'",
                });
            }
            else if (!ConfigJson.Same(current.Body, body))
            {
                changes.Add(new ConfigChange
                {
                    Key = key, Kind = ConfigChangeKind.Change, Desired = desired[key],
                    Summary = $"change test case '{key}'", Details = Parts(current.Body, body),
                });
            }
        }

        changes.AddRange(stored.Keys.Where(k => !desired.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => new ConfigChange
        {
            Key = k, Kind = ConfigChangeKind.Destructive, Summary = $"delete test case '{k}'",
        }));

        return changes;
    }

    /// <summary>The parts of a case that differ, so a plan says more than "changed".</summary>
    private static List<string> Parts(TestCaseBody held, TestCaseBody wanted)
    {
        var parts = new List<string>();
        var compared = new (string Name, bool Same)[]
        {
            ("description", ConfigJson.Same(held.Description, wanted.Description)),
            ("given", ConfigJson.Same(held.Given, wanted.Given)),
            ("when", ConfigJson.Same(held.When, wanted.When)),
            ("expect", ConfigJson.Same(held.Expect, wanted.Expect)),
        };
        parts.AddRange(compared.Where(c => !c.Same).Select(c => $"{c.Name} changes"));
        return parts;
    }

    /// <summary>The case as it is stored and compared: the description and the skipped names trimmed, as the text check reads them.</summary>
    private static TestCaseBody Normalised(TestCaseBody body) => new()
    {
        Description = body.Description?.Trim(), Given = body.Given, When = body.When, Expect = Normalised(body.Expect),
    };

    /// <summary>The expectation with each skipped action trimmed, since two names that differ by padding are one name.</summary>
    private static TestCaseExpect? Normalised(TestCaseExpect? expect) => expect is null ? null : new TestCaseExpect
    {
        Emails = expect.Emails, Sms = expect.Sms, Requests = expect.Requests, Entries = expect.Entries, Runs = expect.Runs,
        None = expect.None, Skipped = expect.Skipped?.Select(s => s?.Trim()).ToList(),
        Queries = expect.Queries, Created = expect.Created, Published = expect.Published, Builds = expect.Builds,
        Extra = expect.Extra,
    };
}
