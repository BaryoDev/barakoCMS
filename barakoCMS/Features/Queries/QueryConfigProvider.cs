using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Retention;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Queries;

/// <summary>
/// What one config run shares between the <c>queries</c> section and the sections that name a saved query:
/// the slugs the document's own section holds, or null when the document has none. Scoped, so it lives and
/// dies with the run the providers are resolved in.
/// </summary>
internal sealed class ConfigQueryScope
{
    public IReadOnlySet<string>? Slugs { get; set; }
}

/// <summary>A saved query as a config document writes it: the body <c>POST /api/queries</c> takes, less the slug, in its parts form.</summary>
/// <remarks>
/// An export writes the parts and never the text, since a query always has its parts and a stored one may have no text form. An
/// empty list of groups or measures is the same as none, so a document that says it and one that leaves it out plan alike.
/// </remarks>
internal sealed record QueryConfig
{
    public string Name { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public List<QueryFilter> Filters { get; init; } = [];
    public string? SortField { get; init; }
    public bool Descending { get; init; }
    public int Limit { get; init; } = QueryDefinition.DefaultLimit;
    public List<string> Fields { get; init; } = [];
    public QueryRange? Range { get; init; }
    public List<QueryGroup>? GroupBy { get; init; }
    public List<QueryMeasure>? Measures { get; init; }
    public QueryWithout? Without { get; init; }

    public static QueryConfig Of(QueryDefinition q) => new()
    {
        Name = q.Name,
        ContentType = q.ContentType,
        Filters = q.Filters ?? [],
        SortField = q.SortField,
        Descending = q.Descending,
        Limit = q.Limit,
        Fields = q.Fields ?? [],
        Range = q.Range,
        GroupBy = q.GroupBy is { Count: > 0 } ? q.GroupBy : null,
        Measures = q.Measures is { Count: > 0 } ? q.Measures : null,
        Without = q.Without,
    };
}

/// <summary>
/// The <c>queries</c> section: the saved queries a tenant holds, each under its slug.
/// </summary>
/// <remarks>
/// <para>
/// A query's document is the body <c>POST /api/queries</c> takes, so it may be given as its parts or as <c>text</c>, and
/// it is held to the rules of that route and no others: <see cref="QuerySave"/> is the code the route runs, so a document
/// cannot store a query the route would refuse, and the plan says so in the route's own words. Every query in the document
/// is checked on every plan and apply, as the caller who sends it, since an aggregate is judged against what that caller
/// may read. The section needs a signed-in caller for that reason, so a seed file skips it.
/// </para>
/// <para>
/// The section runs after the content types and the permission rules and before the workflows and screens, so a query may
/// name a type the same document creates and a dashboard may name a query it creates. A live query the document leaves out
/// is marked deleted, as <c>DELETE /api/queries/{slug}</c> does it, which a restore undoes, and the plan calls that
/// destructive. A document whose key names a deleted query replaces it, as a save over a deleted slug does.
/// </para>
/// </remarks>
internal sealed class QueryConfigProvider(
    IDocumentSession session,
    IQueryRunner runner,
    IContextQueryRunner contextRunner,
    IPermissionResolver permissions,
    ISensitivityService sensitivity,
    TenantContext tenant,
    ConfigQueryScope shared) : IConfigProvider
{
    public const string SectionName = "queries";

    /// <summary>Errors a plan lists. A query past them is counted, not checked.</summary>
    public const int MaxErrors = 100;

    /// <summary>
    /// The most queries one apply changes, whether it creates, changes or removes them, and the most a document holds. An apply
    /// locks every changed slug in one transaction, so the count is bounded as the content types are, and by the same number.
    /// </summary>
    public const int MaxPerApply = barakoCMS.Features.ContentType.ContentTypeConfigProvider.MaxPerApply;

    public const string PersonOnlyMessage =
        "A saved query is checked against what the person who saves it may read, so a document that holds one needs a signed-in caller.";

    private static readonly JsonSerializerOptions Strict = new(ConfigJson.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Planned(SaveQueryRequest Body, QueryDefinition Candidate);

    /// <summary>What each query of the last plan was checked to, so an apply writes what the plan reported.</summary>
    private readonly Dictionary<string, Planned> planned = new(StringComparer.Ordinal);

    public string Section => SectionName;

    public int Order => 350;

    public string ReadCapability => SystemCapabilities.ManageQueries;

    public string WriteCapability => SystemCapabilities.ManageQueries;

    public bool AppliesAsHost => false;

    public async Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken ct)
    {
        var stored = (await session.Query<QueryDefinition>().Where(q => q.DeletedAt == null).ToListAsync(ct))
            .OrderBy(q => q.Slug, StringComparer.Ordinal).ToList();
        if (stored.Count == 0)
        {
            return null;
        }

        return new ConfigSectionExport
        {
            Documents = stored.ToDictionary(q => q.Slug, q => ConfigJson.ToElement(QueryConfig.Of(q)), StringComparer.Ordinal),
        };
    }

    public async Task<ConfigSectionPlan> PlanAsync(
        IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken ct)
    {
        planned.Clear();
        shared.Slugs = desired.Keys.ToHashSet(StringComparer.Ordinal);
        if (desired.Count > MaxPerApply)
        {
            return new ConfigSectionPlan
            {
                Section = Section,
                Errors = [$"The document holds {desired.Count} saved queries, and an apply takes at most {MaxPerApply}."],
            };
        }

        if (desired.Count > 0 && caller.Principal is null)
        {
            return new ConfigSectionPlan { Section = Section, Refusals = [PersonOnlyMessage] };
        }

        var all = await session.Query<QueryDefinition>().ToListAsync(ct);
        var stored = all.Where(q => q.DeletedAt is null).ToDictionary(q => q.Slug, StringComparer.Ordinal);
        var deleted = all.Where(q => q.DeletedAt is not null).Select(q => q.Slug).ToHashSet(StringComparer.Ordinal);
        var (valid, errors) = await CheckAllAsync(desired, caller.Principal, ct);
        var notes = valid.Where(k => !stored.ContainsKey(k) && deleted.Contains(k))
            .Select(k => $"'{k}' is held by a deleted query. Applying this replaces it, as saving over a deleted slug does, and its old definition is gone for good.")
            .ToList();

        var changes = Changes(valid, desired, stored);
        if (changes.Count > MaxPerApply)
        {
            // Creates, changes and removals each take a lock, so what a section leaves out counts as much as what it holds.
            errors.Add($"The document changes {changes.Count} saved queries, and an apply takes at most {MaxPerApply}.");
            return new ConfigSectionPlan { Section = Section, Errors = errors, Notes = notes };
        }

        return new ConfigSectionPlan { Section = Section, Changes = changes, Errors = errors, Notes = notes };
    }

    public async Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken ct)
    {
        var errors = new List<string>();
        if (plan.Changes.Count == 0)
        {
            return errors;
        }

        if (caller.Principal is not { } actor)
        {
            return [PersonOnlyMessage];
        }

        // The locks a save and a delete over a deleted slug take, taken lowest slug first, before anything is read.
        foreach (var key in plan.Changes.Select(c => c.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            await DeletedObjectLock.TakeAsync(session, DeletedObjectLock.QueryKey(session.TenantId, key), ct);
        }

        var held = (await session.Query<QueryDefinition>().ToListAsync(ct)).ToDictionary(q => q.Slug, StringComparer.Ordinal);
        foreach (var change in plan.Changes)
        {
            held.TryGetValue(change.Key, out var current);
            if (change.Desired is not { } document)
            {
                await DeleteAsync(current, actor, ct);
            }
            else if (SinceThePlan(change, current) is { } stale)
            {
                errors.Add(stale);
            }
            else if (await ReadyAsync(change.Key, document, actor, errors, ct) is { } ready)
            {
                await StoreAsync(change.Key, current, ready, actor, ct);
            }
        }

        return errors;
    }

    /// <summary>Why a change no longer fits what is stored, or null: a change to a query that is gone, or a creation of one that is there.</summary>
    private static string? SinceThePlan(ConfigChange change, QueryDefinition? current)
    {
        var live = current is { DeletedAt: null };
        return change.Kind switch
        {
            ConfigChangeKind.Change when !live => $"'{change.Key}': the query was deleted since this was planned. Plan again.",
            ConfigChangeKind.Create when live => $"'{change.Key}': a query with this slug was saved since this was planned. Plan again.",
            _ => null,
        };
    }

    /// <summary>
    /// Every query of the document read and checked, in key order: the keys that pass, and the errors of the ones that
    /// do not, <see cref="MaxErrors"/> at most, then up to two lines that count the errors and the queries left out.
    /// </summary>
    private async Task<(List<string> Valid, List<string> Errors)> CheckAllAsync(
        IReadOnlyDictionary<string, JsonElement> desired, ClaimsPrincipal? caller, CancellationToken ct)
    {
        var valid = new List<string>();
        var errors = new List<string>();
        var skipped = 0;
        foreach (var (key, document) in desired.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (errors.Count >= MaxErrors)
            {
                skipped++;
            }
            else if (await ReadyAsync(key, document, caller!, errors, ct) is not null)
            {
                valid.Add(key);
            }
        }

        if (errors.Count > MaxErrors)
        {
            var more = errors.Count - MaxErrors;
            errors.RemoveRange(MaxErrors, more);
            errors.Add($"{more} more errors are not listed.");
        }

        if (skipped > 0)
        {
            errors.Add($"{skipped} more queries are not checked, since the errors above fill the list.");
        }

        return (valid, errors);
    }

    /// <summary>The query read and checked as the route checks a save, or null with the reasons added to <paramref name="errors"/>.</summary>
    private async Task<Planned?> ReadyAsync(string key, JsonElement document, ClaimsPrincipal caller, List<string> errors, CancellationToken ct)
    {
        if (planned.TryGetValue(key, out var held))
        {
            return held;
        }

        var found = new List<string>();
        var shown = Quote(key);
        if (Read(key, document, found) is { } body)
        {
            var refusal = QuerySave.BodyRefusal(body);
            if (refusal is null)
            {
                var candidate = new QueryDefinition { Slug = key };
                QuerySave.CopyFrom(candidate, body);
                refusal = await QuerySave.RefusalAsync(session, runner, contextRunner, permissions, sensitivity, candidate, caller, ct);
                if (refusal is null)
                {
                    return planned[key] = new Planned(body, candidate);
                }
            }

            found.Add($"'{shown}': {PlainText.Clean(refusal)}");
        }

        errors.AddRange(found);
        return null;
    }

    /// <summary>The body of a document, read strictly, with the key as its slug, or null with the reasons added to <paramref name="errors"/>.</summary>
    private static SaveQueryRequest? Read(string key, JsonElement document, List<string> errors)
    {
        var shown = Quote(key);
        if (document.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"'{shown}': a saved query is a JSON object.");
            return null;
        }

        SaveQueryRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<SaveQueryRequest>(document, Strict);
        }
        catch (JsonException ex)
        {
            errors.Add($"'{shown}': {Describe(ex)}");
            return null;
        }

        if (body is null)
        {
            errors.Add($"'{shown}': a saved query is a JSON object.");
            return null;
        }

        if (!string.IsNullOrEmpty(body.Slug) && !string.Equals(body.Slug, key, StringComparison.Ordinal))
        {
            errors.Add($"'{shown}': slug: a query's slug is its key, so a slug property must be '{shown}', not '{Quote(body.Slug)}'.");
            return null;
        }

        // A null the document wrote is the empty text a route body would have had, so the route's own sentence says it.
        body.Slug = key;
        body.Name ??= string.Empty;
        body.ContentType ??= string.Empty;
        return body;
    }

    /// <summary>The property the reader stopped at, and what is wrong with it, without the reader's own type names.</summary>
    private static string Describe(JsonException ex)
    {
        var property = Quote((ex.Path ?? string.Empty).TrimStart('$', '.'), 120);
        if (property.Length == 0)
        {
            property = "the query";
        }

        return ex.Message.Contains("could not be mapped", StringComparison.Ordinal)
            ? $"{property}: a saved query has no such property."
            : $"{property}: the value is not the kind this property takes.";
    }

    private static string Quote(string? value, int max = 40)
    {
        var text = value ?? string.Empty;
        return PlainText.Clean(text.Length > max ? PlainText.Cut(text, max) + "..." : text);
    }

    private async Task StoreAsync(string key, QueryDefinition? current, Planned ready, ClaimsPrincipal actor, CancellationToken ct)
    {
        var created = current is null || current.DeletedAt is not null;
        var definition = current ?? new QueryDefinition { Id = Guid.NewGuid(), Slug = key };
        if (current is { DeletedAt: not null })
        {
            // A deleted query still holds the slug, and saving over it reuses the row, as the route does.
            definition.CreatedAt = DateTime.UtcNow;
            definition.DeletedAt = null;
        }

        QuerySave.CopyFrom(definition, ready.Body);
        session.Store(definition);
        await QuerySave.RecordAsync(session, tenant.Slug, definition, created, actor, ct);
    }

    /// <summary>Marked deleted, as the delete route does, so a document that left a query out by mistake can be put right with a restore.</summary>
    private async Task DeleteAsync(QueryDefinition? current, ClaimsPrincipal actor, CancellationToken ct)
    {
        if (current is not { DeletedAt: null })
        {
            return;
        }

        current.DeletedAt = DateTime.UtcNow;
        session.Store(current);
        await QuerySave.RecordDeletedAsync(session, tenant.Slug, current, actor, ct);
    }

    private List<ConfigChange> Changes(
        List<string> valid, IReadOnlyDictionary<string, JsonElement> desired, Dictionary<string, QueryDefinition> stored)
    {
        var changes = new List<ConfigChange>();
        foreach (var key in valid)
        {
            if (!stored.TryGetValue(key, out var current))
            {
                changes.Add(new ConfigChange { Key = key, Kind = ConfigChangeKind.Create, Desired = desired[key], Summary = $"create query '{key}'" });
            }
            else if (Differences(QueryConfig.Of(current), QueryConfig.Of(planned[key].Candidate)) is { Count: > 0 } parts)
            {
                changes.Add(new ConfigChange
                {
                    Key = key, Kind = ConfigChangeKind.Change, Desired = desired[key], Summary = $"change query '{key}'", Details = parts,
                });
            }
        }

        changes.AddRange(stored.Keys.Where(k => !desired.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => new ConfigChange
        {
            Key = k,
            Kind = ConfigChangeKind.Destructive,
            Summary = $"delete query '{k}', which is marked deleted and can be restored. A dashboard tile, a Query step or a request definition that names it stops running",
        }));

        return changes;
    }

    /// <summary>The parts of a stored query the checked one changes.</summary>
    private static List<string> Differences(QueryConfig held, QueryConfig wanted)
    {
        var compared = new (string Name, bool Same)[]
        {
            ("name", string.Equals(held.Name, wanted.Name, StringComparison.Ordinal)),
            ("content type", string.Equals(held.ContentType, wanted.ContentType, StringComparison.Ordinal)),
            ("filters", ConfigJson.Same(held.Filters, wanted.Filters)),
            ("sort field", string.Equals(held.SortField, wanted.SortField, StringComparison.Ordinal)),
            ("descending", held.Descending == wanted.Descending),
            ("limit", held.Limit == wanted.Limit),
            ("fields", ConfigJson.Same(held.Fields, wanted.Fields)),
            ("range", ConfigJson.Same(held.Range, wanted.Range)),
            ("groups", ConfigJson.Same(held.GroupBy, wanted.GroupBy)),
            ("measures", ConfigJson.Same(held.Measures, wanted.Measures)),
            ("without", ConfigJson.Same(held.Without, wanted.Without)),
        };

        return [.. compared.Where(c => !c.Same).Select(c => $"{c.Name} changes")];
    }
}
