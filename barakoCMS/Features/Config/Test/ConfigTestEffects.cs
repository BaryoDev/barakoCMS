using barakoCMS.Infrastructure.Multitenancy;
using System.Globalization;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// What a case left in the scratch tenant besides what the capture kept: the entries its workflows made, the messages a
/// Publish step stored, the builds a BuildHook step left pending, and the rows the saved queries it names return. They
/// are shaped as captured items so they are matched the way messages are.
/// </summary>
/// <remarks>
/// Every read names the scratch tenant (<see cref="ConfigTestEntries.RequireScratch"/>) and is cut at
/// <see cref="MaxRead"/> rows for each kind, so a case that made a thousand rows is read as a hundred and is said to have
/// been cut. Nothing here stores a row, and nothing leaves: a stored message is read and never given to a transport, and a
/// pending build is read and never fired.
/// </remarks>
internal sealed class ConfigTestEffects
{
    /// <summary>The most rows of each kind one case reads.</summary>
    public const int MaxRead = 100;

    /// <summary>The longest one saved query may take in a case.</summary>
    internal static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

    public const string CreatedKind = "created";
    public const string PublishedKind = "published";
    public const string BuildKind = "build";

    private const int MaxFieldLength = 2000;

    /// <summary>The effects as captured items, in the order they were made.</summary>
    public List<CapturedOutbound> Items { get; } = [];

    /// <summary>The rows each saved query the case names returned, or why it did not run, by the slug.</summary>
    public Dictionary<string, QueryOutcome> Queries { get; } = new(StringComparer.Ordinal);

    /// <summary>The kinds that had more than <see cref="MaxRead"/> rows, so the rest were not read.</summary>
    public List<string> Cut { get; } = [];

    /// <summary>What a saved query returned in the scratch tenant: its rows, or the reason it did not run.</summary>
    internal readonly record struct QueryOutcome(int Rows, string? Refusal);

    /// <summary>
    /// Reads what the case left. <paramref name="ids"/> are the entries the case gave or saved, which are not "created", and
    /// <paramref name="queries"/> are the slugs of the saved queries it expects the rows of.
    /// </summary>
    public static async Task<ConfigTestEffects> ReadAsync(
        ScratchScope scope, IReadOnlyDictionary<string, Guid> ids, IReadOnlyCollection<string> queries, CancellationToken ct)
    {
        var tenantId = ConfigTestEntries.RequireScratch(scope);
        var effects = new ConfigTestEffects();
        await using var read = scope.Services.GetRequiredService<IDocumentStore>().QuerySession(tenantId);

        var made = (await read.Query<barakoCMS.Models.Content>().OrderBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .Take(ids.Count + MaxRead + 1).ToListAsync(ct)).Where(c => !ids.Values.Contains(c.Id)).ToList();
        effects.Take(made, CreatedKind, c => Created(c, scope.Slug));

        var messages = await read.Query<OutboxMessage>().OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Take(MaxRead + 1).ToListAsync(ct);
        effects.Take(messages, PublishedKind, m => Published(m, scope.Slug));

        var builds = await read.Query<PendingBuild>().OrderBy(b => b.FireAt).ThenBy(b => b.Id).Take(MaxRead + 1).ToListAsync(ct);
        effects.Take(builds, BuildKind, b => Build(b, scope.Slug));

        await effects.RunQueriesAsync(scope, read, queries, ct);
        return effects;
    }

    /// <summary>Whether a saved query the case names is not in the scratch tenant, so the case cannot be judged. The first one that is not.</summary>
    public string? MissingQuery => Queries.FirstOrDefault(q => q.Value.Refusal == NotThere).Key;

    internal const string NotThere = "the saved query is not in the test tenant";

    /// <summary>Adds what each kind kept to the answer, cut at <paramref name="listed"/> items of each kind. How many were left out.</summary>
    public int AddTo(CapturedResult captured, int listed, int shown)
    {
        var omitted = 0;
        foreach (var item in Items)
        {
            var count = item.Kind switch { CreatedKind => captured.Created.Count, PublishedKind => captured.Published.Count, _ => captured.Builds.Count };
            if (count >= listed)
            {
                omitted++;
                continue;
            }

            switch (item.Kind)
            {
                case CreatedKind:
                    captured.Created.Add(new CapturedCreated(
                        item.Fields.GetValueOrDefault("type"),
                        item.Fields.Where(f => f.Key.StartsWith("data.", StringComparison.Ordinal)).Take(listed)
                            .ToDictionary(f => f.Key[5..], f => ConfigTestText.Clean(f.Value, shown))));
                    break;
                case PublishedKind:
                    captured.Published.Add(new CapturedPublished(
                        item.Fields.GetValueOrDefault("topic"), item.Fields.GetValueOrDefault("messageType"), ConfigTestText.Clean(item.Fields.GetValueOrDefault("body"), shown)));
                    break;
                default:
                    captured.Builds.Add(new CapturedBuild(item.Fields.GetValueOrDefault("preset"), item.Fields.GetValueOrDefault("host")));
                    break;
            }
        }

        captured.Queries.AddRange(Queries.Take(listed).Select(q => new CapturedQuery(q.Key, q.Value.Rows, q.Value.Refusal)));
        return omitted;
    }

    private void Take<T>(IReadOnlyList<T> rows, string kind, Func<T, CapturedOutbound> item)
    {
        if (rows.Count > MaxRead)
        {
            Cut.Add(kind);
        }

        Items.AddRange(rows.Take(MaxRead).Select(item));
    }

    private async Task RunQueriesAsync(ScratchScope scope, IQuerySession read, IReadOnlyCollection<string> slugs, CancellationToken ct)
    {
        if (slugs.Count == 0)
        {
            return;
        }

        var wanted = slugs.ToArray();
        var found = (await read.Query<QueryDefinition>().Where(q => q.DeletedAt == null && wanted.Contains(q.Slug)).ToListAsync(ct))
            .ToDictionary(q => q.Slug, StringComparer.Ordinal);
        var runner = scope.Services.GetRequiredService<IContextQueryRunner>();
        foreach (var slug in wanted)
        {
            if (!found.TryGetValue(slug, out var definition))
            {
                Queries[slug] = new QueryOutcome(0, NotThere);
                continue;
            }

            // Read with no user, so only Public fields pass, since only the rows are counted and the scratch tenant holds nothing but the case's own entries.
            var result = await runner.RunAsync(
                definition, new QueryRunContext(new Dictionary<string, string>()) { AsActor = false, Timeout = QueryTimeout }, ct);
            Queries[slug] = new QueryOutcome(result.Count, result.Ok ? null : ConfigTestText.Clean(result.Refusal, 200));
        }
    }

    private static CapturedOutbound Created(barakoCMS.Models.Content content, string slug)
    {
        var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["type"] = content.ContentType };
        foreach (var (name, value) in content.Data.Take(MaxRead))
        {
            fields["data." + name] = ConfigTestText.Clean(PlainText(value), MaxFieldLength);
        }

        return new CapturedOutbound(CreatedKind, slug, fields);
    }

    private static CapturedOutbound Published(OutboxMessage message, string slug) => new(PublishedKind, slug, new Dictionary<string, string?>
    {
        ["topic"] = message.Topic,
        ["messageType"] = message.MessageType,
        ["body"] = ConfigTestText.Clean(message.Body, MaxFieldLength),
    });

    private static CapturedOutbound Build(PendingBuild build, string slug) => new(BuildKind, slug, new Dictionary<string, string?>
    {
        ["preset"] = BuildHookPresets.PresetOf(build.Parameters),
        ["url"] = BuildHookPresets.UrlFor(build.Parameters),
        ["host"] = HostOf(BuildHookPresets.UrlFor(build.Parameters)),
    });

    /// <summary>The host of an address, which is all a returned build says of it: the rest of a hook's address can be its secret.</summary>
    internal static string? HostOf(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : null;

    /// <summary>A stored value as text: a string as it is, a number or a switch as JSON writes it, anything else as JSON.</summary>
    internal static string? PlainText(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.GetRawText(),
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(value),
    };

    /// <summary>Whether two values are the same: equal as text, or both numbers of the same value.</summary>
    internal static bool SameValue(string? want, string? got) =>
        string.Equals(want, got, StringComparison.Ordinal)
        || (decimal.TryParse(want, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
            && decimal.TryParse(got, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && a == b);
}
