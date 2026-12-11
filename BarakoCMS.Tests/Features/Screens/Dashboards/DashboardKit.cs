using System.Net;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>A tenant with a content type, saved aggregate queries over it, a role that reads it and the callers that save dashboards.</summary>
internal sealed class DashboardKit(IntegrationTestFixture fixture)
{
    public ScreenKit Screens { get; } = new(fixture);

    /// <summary>The tenant, its content type, a role that reads every field of it, and a manager who may save a dashboard.</summary>
    public sealed record World(string Tenant, ContentTypeDefinition Type, Role Clerk, HttpClient Manager, string Totals, string ByTitle, string Ranged);

    public async Task<World> WorldAsync()
    {
        var tenant = await Screens.TenantAsync();
        var day = ScreenKit.Field("Day");
        day.Type = "date";
        var amount = ScreenKit.Field("Amount");
        amount.Type = "int";
        var type = await Screens.TypeAsync(tenant, day, amount, ScreenKit.Field("Secret", SensitivityLevel.Sensitive));
        var clerk = await Screens.RoleAsync(tenant, [ScreenKit.Reads(type.Name)]);
        var manager = await Screens.ManagerAsync(tenant, SystemCapabilities.ManageQueries);

        var totals = await QueryAsync(tenant, type.Name, Measures());
        var byTitle = await QueryAsync(tenant, type.Name, Measures(), groupBy: "Title");
        var ranged = await QueryAsync(tenant, type.Name, Measures(), range: new QueryRange { Field = "Day", Relative = "thisMonth" });
        return new World(tenant, type, clerk, manager, totals, byTitle, ranged);
    }

    public static List<QueryMeasure> Measures() =>
        [new QueryMeasure { Fn = "count", As = "n" }, new QueryMeasure { Fn = "sum", Field = "Amount", As = "total" }];

    /// <summary>Stores a saved query in the tenant, as a person with <c>manage_queries</c> would have, and returns its slug.</summary>
    public async Task<string> QueryAsync(
        string tenant, string type, List<QueryMeasure>? measures, string? groupBy = null, QueryRange? range = null,
        List<QueryFilter>? filters = null, bool deleted = false, string? slug = null, string? thenBy = null)
    {
        var groups = groupBy is null ? null : new List<QueryGroup> { new() { Field = groupBy } };
        if (thenBy is not null)
        {
            groups?.Add(new QueryGroup { Field = thenBy });
        }

        var query = new QueryDefinition
        {
            Id = Guid.NewGuid(),
            Slug = slug ?? TestNames.Slug("q"),
            Name = "A query",
            ContentType = type,
            Measures = measures,
            GroupBy = groups,
            Range = range,
            Filters = filters ?? [],
            Fields = measures is null ? ["Title"] : [],
            DeletedAt = deleted ? DateTime.UtcNow : null,
        };
        await Screens.StoreAsync(tenant, query);
        return query.Slug;
    }

    /// <summary>The audit rows of a tenant, read as the platform reads them.</summary>
    public async Task<List<AuditEvent>> AuditAsync(string tenant)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return [.. await session.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(ScreenKit.Ct)];
    }

    /// <summary>Takes a deleted saved query back, as the restore route does.</summary>
    public async Task RestoreAsync(string tenant, string slug)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        var query = await session.Query<QueryDefinition>().FirstAsync(q => q.Slug == slug, ScreenKit.Ct);
        query.DeletedAt = null;
        session.Store(query);
        await session.SaveChangesAsync(ScreenKit.Ct);
    }

    public static object Number(
        string name, string query, string measure = "total", string? bindFrom = null, string? bindTo = null, string? unit = null) =>
        new { name, kind = "number", title = name, query, measure, unit, from = bindFrom, to = bindTo };

    public static object Chart(string name, string query, string series = "n", string? seriesUnit = null) =>
        new { name, kind = "chart", title = name, query, chartType = "bar", series = new[] { new { field = series, label = series, unit = seriesUnit } } };

    public static object Table(string name, string query) => new { name, kind = "table", title = name, query };

    public static object Day(string name, string? @default = null, bool required = false) =>
        new { name, type = "date", label = name, @default, required };

    public static object Dashboard(string slug, string[] roles, object[] tiles, object[]? parameters = null) => new
    {
        slug, title = slug, kind = "dashboard", roles, order = 0, tiles, parameters = parameters ?? [],
    };

    public static string NewSlug() => ScreenKit.Slug("dash");

    /// <summary>Saves through the route and returns the status and the text, so a failure shows its reason.</summary>
    public static async Task<(HttpStatusCode Status, string Text)> TrySaveAsync(HttpClient client, object dashboard)
    {
        var response = await ScreenKit.SaveAsync(client, dashboard);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ScreenKit.Ct));
    }

    /// <summary>
    /// What a refusal says, as text two refusals can be compared by: the status, title, detail, message and errors of the problem
    /// document, and not the request or trace id the host writes into each answer.
    /// </summary>
    public static string Meaning(string text)
    {
        using var document = JsonDocument.Parse(text);
        string[] kept = ["status", "statusCode", "title", "detail", "message", "errors"];
        var parts = document.RootElement.EnumerateObject().Where(p => kept.Contains(p.Name)).Select(p => $"{p.Name}={p.Value.GetRawText()}").ToList();
        parts.Should().NotBeEmpty("the answer is a problem document: " + text);
        return string.Join(";", parts);
    }

    /// <summary>Stores a dashboard as a save would have, bypassing every check, so a test can start from one a later change broke.</summary>
    public async Task<ScreenDefinition> StoreAsync(string tenant, string slug, IEnumerable<Guid> roleIds, params ScreenTile[] tiles)
    {
        var screen = new ScreenDefinition
        {
            Id = Guid.NewGuid(), Slug = slug, Title = slug, Kind = ScreenKinds.Dashboard, RoleIds = [.. roleIds.Select(r => r.ToString())],
            Tiles = [.. tiles], CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        await Screens.StoreAsync(tenant, screen);
        return screen;
    }

    public static ScreenTile NumberTile(string name, string query, string measure = "total", string? bindFrom = null, string? bindTo = null) => new()
    {
        Name = name, Kind = ScreenTileKinds.Number, Title = name, Query = query, Measure = measure, From = bindFrom, To = bindTo,
    };

    public static async Task<JsonElement> JsonAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, ScreenKit.Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, url);
        return await ScreenKit.BodyAsync(response);
    }
}
