using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeInstallCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>Packages that declare data steps, entries to count them against, and snapshots of what a plan or a refusal must leave alone.</summary>
internal static class PackageDataStepCalls
{
    public static object Rename(string id, string type, string from, string to) => new { id, kind = "renameField", type, from, to };

    public static object Default(string id, string type, string field, object value) => new { id, kind = "setDefault", type, field, value };

    /// <summary>A package of one content type with a text field for each name, and the steps its header declares.</summary>
    public static Dictionary<string, object> Pack(string version, string type, string[] fields, params object[] steps)
    {
        var document = Manifest("data-pack", version, null, ("contentTypes", new Dictionary<string, object> { [type] = TypeDoc("Post", fields) }));
        if (steps.Length > 0)
        {
            ((Dictionary<string, object>)document["package"])["dataSteps"] = steps;
        }

        return document;
    }

    /// <summary>The same package with a field the type holds as another level, so a rename from it is not Public.</summary>
    public static Dictionary<string, object> PackWithHidden(string version, string type, string hidden, string[] fields, params object[] steps)
    {
        var document = Pack(version, type, fields, steps);
        document["contentTypes"] = new Dictionary<string, object>
        {
            [type] = new
            {
                displayName = "Post",
                fields = fields.Select(f => new { name = f, displayName = f, type = "string", sensitivity = f == hidden ? "Hidden" : "Public" }).ToArray(),
            },
        };
        return document;
    }

    /// <summary>The same package with a uniqueness rule over <paramref name="unique"/>, one of its fields.</summary>
    public static Dictionary<string, object> PackUnique(string version, string type, string unique, string[] fields, params object[] steps)
    {
        var document = Pack(version, type, fields, steps);
        document["contentTypes"] = new Dictionary<string, object>
        {
            [type] = new
            {
                displayName = "Post",
                fields = fields.Select(f => new { name = f, displayName = f, type = "string" }).ToArray(),
                uniqueness = new[] { new { name = "value-unique", fields = new[] { unique } } },
            },
        };
        return document;
    }

    public static Task SeedAsync(ConfigCallers callers, string? tenant, string type, params Dictionary<string, object>[] entries) =>
        callers.StoreInTenantAsync(tenant, [.. entries.Select(d => (object)new Content
        {
            Id = Guid.NewGuid(), ContentType = type, Status = ContentStatus.Published, Data = d,
        })]);

    /// <summary>Deletes one entry of the type and stores another with <paramref name="data"/>, so the count stays and one entry differs. Content is versioned, so it is not edited in place.</summary>
    public static async Task ReplaceOneEntryAsync(IntegrationTestFixture fixture, string tenant, string type, Dictionary<string, object> data)
    {
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        var id = (await session.Query<Content>().Where(c => c.ContentType == type).Select(c => c.Id).ToListAsync(Ct)).First();
        session.Delete<Content>(id);
        session.Store(new Content { Id = Guid.NewGuid(), ContentType = type, Status = ContentStatus.Published, Data = data });
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>Deletes one entry of the type, so a count taken before is one too many.</summary>
    public static async Task DeleteOneEntryAsync(IntegrationTestFixture fixture, string tenant, string type)
    {
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        session.Delete<Content>((await session.Query<Content>().Where(c => c.ContentType == type).Select(c => c.Id).ToListAsync(Ct)).First());
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The same entry <paramref name="count"/> times, each its own document.</summary>
    public static Dictionary<string, object>[] Entries(int count, Func<Dictionary<string, object>> data) =>
        [.. Enumerable.Range(0, count).Select(_ => data())];

    /// <summary>A content type the tenant holds, outside every package, with a rollup that sums <paramref name="field"/> of <paramref name="type"/>.</summary>
    public static Task StoreRollupOverAsync(ConfigCallers callers, string tenant, string type, string field) =>
        callers.StoreInTenantAsync(tenant, new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = TestNames.Compact("report"),
            Fields = [new() { Name = "Total", Type = "int", Rollup = new() { From = type, Via = "Post", Fn = "sum", Field = field } }],
        });

    /// <summary>A package of two content types, with the steps its header declares.</summary>
    public static Dictionary<string, object> PackTwo(string version, string first, string[] firstFields, string second, string[] secondFields, params object[] steps)
    {
        var document = Manifest("data-pack", version, null, ("contentTypes", new Dictionary<string, object>
        {
            [first] = TypeDoc("First", firstFields),
            [second] = TypeDoc("Second", secondFields),
        }));
        if (steps.Length > 0)
        {
            ((Dictionary<string, object>)document["package"])["dataSteps"] = steps;
        }

        return document;
    }

    /// <summary>The entries of the type in the tenant, as stored.</summary>
    public static async Task<List<Content>> EntryListAsync(ConfigCallers callers, string tenant, string type) =>
        [.. (await callers.InTenantAsync(tenant, s => s.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct)))!.OrderBy(e => e.Id)];

    /// <summary>The number of events each entry of the type has, in id order. A seeded entry has none until something writes it.</summary>
    public static async Task<List<long>> StreamVersionsAsync(ConfigCallers callers, string tenant, string type) =>
        (await callers.InTenantAsync(tenant, async s =>
        {
            var versions = new List<long>();
            foreach (var entry in await s.Query<Content>().Where(c => c.ContentType == type).OrderBy(c => c.Id).ToListAsync(Ct))
            {
                versions.Add((await s.Events.FetchStreamStateAsync(entry.Id, Ct))?.Version ?? 0);
            }

            return versions;
        }))!;

    public static JsonElement PackageOf(JsonElement body) => body.GetProperty("package");

    public static List<JsonElement> StepsOf(JsonElement body) => [.. UpgradeOf(body).GetProperty("dataSteps").EnumerateArray()];

    public static string[] Names(JsonElement element) => [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

    /// <summary>Every entry of the type in the tenant, as stored, in a fixed order.</summary>
    public static async Task<string> EntriesAsync(ConfigCallers callers, string tenant, string type)
    {
        var entries = await callers.InTenantAsync(tenant, s => s.Query<Content>().Where(c => c.ContentType == type).ToListAsync(Ct));
        return JsonSerializer.Serialize(entries!.OrderBy(e => e.Id).Select(e => new { e.Id, e.Data, e.UpdatedAt, e.Status }));
    }

    /// <summary>The tenant's content types, as stored.</summary>
    public static async Task<string> TypesAsync(ConfigCallers callers, string tenant) =>
        JsonSerializer.Serialize((await callers.InTenantAsync(tenant, s => s.Query<ContentTypeDefinition>().ToListAsync(Ct)))!
            .OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new { t.Name, Fields = t.Fields.Select(f => f.Name).ToList() }));

    /// <summary>The record, the kept file, the types and the entries, and the ids of the audit entries unless <paramref name="audit"/> is false, which a plan must not change.</summary>
    public static async Task<string> SnapshotAsync(ConfigCallers callers, string tenant, string type, bool audit = true)
    {
        var row = await RowAsync(callers, tenant);
        var file = await FileAsync(callers, tenant);
        var events = audit
            ? await callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(Ct))
            : [];
        return JsonSerializer.Serialize(new
        {
            row,
            file,
            audit = events!.OrderBy(e => e.Id).Select(e => e.Id),
            types = await TypesAsync(callers, tenant),
            entries = await EntriesAsync(callers, tenant, type),
        });
    }

    /// <summary>Everything the tenant's audit log holds, as text, for a search for a value that must not be in it.</summary>
    public static async Task<string> AuditTextAsync(ConfigCallers callers, string tenant) =>
        JsonSerializer.Serialize((await callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(Ct)))!);
}
