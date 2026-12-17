using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config.Screens;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using Marten;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>Tenants, documents and readers for the tests of the <c>queries</c> section of a config document.</summary>
internal sealed class QueryConfigKit(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ScreenConfigKit Config { get; } = new(fixture);

    /// <summary>A tenant with a content type (Title, Notes and a number called Amount), a role that reads it, and a platform administrator.</summary>
    public sealed record World(string Tenant, ContentTypeDefinition Type, Role Clerk, HttpClient Admin);

    public async Task<World> WorldAsync()
    {
        var tenant = await Config.Screens.TenantAsync();
        var amount = ScreenKit.Field("Amount");
        amount.Type = "int";
        var type = await Config.Screens.TypeAsync(tenant, amount);
        var clerk = await Config.Screens.RoleAsync(tenant, [ScreenKit.Reads(type.Name)]);
        return new World(tenant, type, clerk, await Config.Callers.SuperAdminAsync(tenant));
    }

    public static string Slug(string prefix = "qc") => TestNames.Slug(prefix);

    /// <summary>A query that returns rows, in its parts form.</summary>
    public static Dictionary<string, object?> Rows(string type, string name = "Open items", string[]? fields = null, int limit = 100) => new()
    {
        ["name"] = name, ["contentType"] = type, ["fields"] = fields ?? ["Title"], ["limit"] = limit,
    };

    /// <summary>An aggregate query: a count and a sum of Amount for each Title.</summary>
    public static Dictionary<string, object?> Totals(string type, string name = "Totals") => new()
    {
        ["name"] = name,
        ["contentType"] = type,
        ["groupBy"] = new[] { new { field = "Title" } },
        ["measures"] = new object[] { new { fn = "count", @as = "n" }, new { fn = "sum", field = "Amount", @as = "total" } },
    };

    /// <summary>An aggregate query with no group: one count, which a number tile of a dashboard can show.</summary>
    public static Dictionary<string, object?> Count(string type, string name = "Visits") => new()
    {
        ["name"] = name,
        ["contentType"] = type,
        ["measures"] = new object[] { new { fn = "count", @as = "n" } },
    };

    /// <summary>The same body with the slug the save route takes in it.</summary>
    public static Dictionary<string, object?> ForRoute(string slug, Dictionary<string, object?> body) => new(body) { ["slug"] = slug };

    public static Dictionary<string, object> Document(params (string Slug, Dictionary<string, object?> Body)[] queries) => new()
    {
        ["version"] = 1,
        ["queries"] = queries.ToDictionary(q => q.Slug, q => (object)q.Body),
    };

    public static Task<HttpResponseMessage> SaveAsync(HttpClient client, object query) => client.PostAsJsonAsync("/api/queries", query, Ct);

    /// <summary>Saves through the route and says what the route said when it did not take the query.</summary>
    public static async Task SaveOkAsync(HttpClient client, string slug, Dictionary<string, object?> body)
    {
        var response = await SaveAsync(client, ForRoute(slug, body));
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>Every query of the tenant, live and deleted, in slug order.</summary>
    public async Task<List<QueryDefinition>> StoredAsync(string tenant) =>
        [.. (await Config.Callers.InTenantAsync(tenant, s => s.Query<QueryDefinition>().ToListAsync(Ct)))!.OrderBy(q => q.Slug, StringComparer.Ordinal)];

    public async Task<List<AuditEvent>> AuditAsync(string tenant, string actionPrefix = "query.") =>
        [.. (await Config.Callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(Ct)))!
            .Where(e => e.Action.StartsWith(actionPrefix, StringComparison.Ordinal)).OrderBy(e => e.CreatedAt)];

    public static string[] Names(JsonElement section) => [.. section.EnumerateObject().Select(p => p.Name)];

    /// <summary>The reasons a refused route call lists.</summary>
    public static List<string> RouteReasons(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("reason").GetString()!)];
}
