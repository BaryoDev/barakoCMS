using barakoCMS.Infrastructure.Multitenancy;
using System.Text.Json;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Config.Test;

/// <summary>
/// The saved queries a case expects the rows of. They are not part of a config document, so the route reads the ones the
/// cases name from the caller's tenant, and the run copies them into the scratch tenant, where each is run and its rows
/// are counted. Nothing in a copy is returned but the number of rows.
/// </summary>
internal static class ConfigTestQueries
{
    /// <summary>The most saved queries one call copies into the scratch tenant.</summary>
    public const int MaxCopied = 100;

    /// <summary>The slugs of the saved queries the case expects the rows of, each once.</summary>
    public static List<string> SlugsOf(TestCaseBody body) =>
        [.. (body.Expect?.Queries ?? []).Select(q => q?.Query).Where(s => s is { Length: > 0 }).Select(s => s!).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The slugs of the saved queries the cases a call runs expect the rows of, in order. Read before any rule of the plan
    /// has run, so it is bounded on its own: no more cases than a call runs, and a case that names more queries than a case may
    /// is left out, since the plan of the section refuses it. A case that cannot be read is left out for the same reason.
    /// </summary>
    public static List<string> NamedBy(JsonElement overlay, IReadOnlyList<string>? only, ConfigTestRouteOptions options)
    {
        var keys = ConfigTestChoice.Choose(ConfigTestChoice.KeysIn(overlay), only, options, out _, out _).ToHashSet(StringComparer.Ordinal);
        var slugs = new List<string>();
        if (keys.Count == 0 || keys.Count > options.MaxCasesPerRun)
        {
            return slugs;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in overlay.GetProperty(TestCaseConfigProvider.SectionName).EnumerateObject().Where(p => keys.Contains(p.Name)))
        {
            if (TestCaseReader.Read(property.Name, property.Value, [], keepModuleKeys: true) is not { } body || body.Expect?.Queries?.Count > TestCaseRules.MaxQueriesPerCase)
            {
                continue;
            }

            slugs.AddRange(SlugsOf(body).Where(seen.Add));
        }

        return slugs;
    }

    /// <summary>
    /// The live saved queries of the session's tenant with these slugs. More than <see cref="MaxCopied"/> slugs throw, since
    /// a caller that has not refused them would otherwise run a case on a copy that silently lacks some.
    /// </summary>
    public static async Task<List<QueryDefinition>> ReadAsync(IQuerySession session, IReadOnlyCollection<string> slugs, CancellationToken ct)
    {
        EnsureWithinBound(slugs.Count);
        var wanted = slugs.ToArray();
        return wanted.Length == 0
            ? []
            : [.. await session.Query<QueryDefinition>().Where(q => q.DeletedAt == null && wanted.Contains(q.Slug)).OrderBy(q => q.Slug).Take(MaxCopied).ToListAsync(ct)];
    }

    private static void EnsureWithinBound(int count)
    {
        if (count > MaxCopied)
        {
            throw new ArgumentException($"{count} saved queries is more than a call copies ({MaxCopied}). The caller refuses them first.", "slugs");
        }
    }

    /// <summary>Stores a copy of each query in the scratch tenant, under a new id. Refuses a scope that is not a scratch tenant's.</summary>
    public static async Task CopyAsync(ScratchScope scope, IReadOnlyList<QueryDefinition> queries, CancellationToken ct)
    {
        ConfigTestEntries.RequireScratch(scope);
        if (queries.Count == 0)
        {
            return;
        }

        var session = scope.Services.GetRequiredService<IDocumentSession>();
        EnsureWithinBound(queries.Count);
        foreach (var query in queries)
        {
            var copy = JsonSerializer.Deserialize<QueryDefinition>(JsonSerializer.Serialize(query)) ?? new QueryDefinition();
            copy.Id = Guid.NewGuid();
            session.Store(copy);
        }

        await session.SaveChangesAsync(ct);
    }
}
