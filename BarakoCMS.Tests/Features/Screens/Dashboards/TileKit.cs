using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>A tenant with a type of orders, the callers that read it and save dashboards, and the calls to a tile's data route.</summary>
internal sealed class TileKit(IntegrationTestFixture fixture)
{
    public DashboardKit Kit { get; } = new(fixture);

    public ScreenKit Screens => Kit.Screens;

    /// <summary>A tenant, its type (Title, Notes, Day, Amount and a Sensitive Secret) and a person who saves dashboards there.</summary>
    public sealed record Shop(string Tenant, ContentTypeDefinition Type, HttpClient Manager);

    /// <summary>A role that reads the type, and a signed-in member who holds it.</summary>
    public sealed record Viewer(Role Role, HttpClient Client);

    /// <summary>What a fetch answered: the status, the body as text, and the headers.</summary>
    public sealed record Got(HttpStatusCode Status, string Text, HttpResponseMessage Response)
    {
        public JsonElement Json => JsonDocument.Parse(Text).RootElement;

        /// <summary>The status, title, detail, message and errors of a problem document, so two refusals can be compared.</summary>
        public string Meaning => DashboardKit.Meaning(Text);
    }

    public async Task<Shop> ShopAsync()
    {
        var tenant = await Screens.TenantAsync();
        var day = ScreenKit.Field("Day");
        day.Type = "datetime";
        var amount = ScreenKit.Field("Amount");
        amount.Type = "decimal";
        var type = await Screens.TypeAsync(tenant, day, amount, ScreenKit.Field("Secret", SensitivityLevel.Sensitive));
        return new Shop(tenant, type, await Screens.ManagerAsync(tenant, SystemCapabilities.ManageQueries));
    }

    /// <summary>An entry of the type for each row, with the day it is dated (now when none).</summary>
    public Task EntriesAsync(Shop shop, params (string Title, decimal Amount, string Notes, DateTime? Day)[] rows) =>
        Screens.StoreAsync(shop.Tenant, [.. rows.Select(r => (object)new Content
        {
            Id = Guid.NewGuid(),
            ContentType = shop.Type.Name,
            Status = ContentStatus.Published,
            Data = new Dictionary<string, object>
            {
                ["Title"] = r.Title, ["Notes"] = r.Notes, ["Amount"] = r.Amount, ["Secret"] = "s",
                ["Day"] = (r.Day ?? DateTime.UtcNow).ToString("O"),
            },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        })]);

    public static (string, decimal, string, DateTime?) Row(string title, decimal amount, string notes = "n", DateTime? day = null) =>
        (title, amount, notes, day);

    /// <summary>A role that reads the type, narrowed to the rows whose Notes equal <paramref name="notes"/> when given, and a member who holds it.</summary>
    public async Task<Viewer> ViewerAsync(Shop shop, string? notes = null, params string[] capabilities)
    {
        var rule = new PermissionRule { Enabled = true };
        if (notes is not null)
        {
            rule.Conditions = new Dictionary<string, object> { ["Notes"] = new Dictionary<string, object> { ["_eq"] = notes } };
        }

        var role = await Screens.RoleAsync(shop.Tenant, [new ContentTypePermission { ContentTypeSlug = shop.Type.Name, Read = rule }], capabilities);
        return new Viewer(role, await Screens.ClientAsync(shop.Tenant, role));
    }

    /// <summary>A member who holds all of <paramref name="roles"/> at once.</summary>
    public async Task<HttpClient> MemberOfAsync(Shop shop, params Role[] roles) => await Screens.ClientAsync(shop.Tenant, roles);

    public Task<string> QueryAsync(Shop shop, List<QueryMeasure>? measures, string? groupBy = null, QueryRange? range = null, List<QueryFilter>? filters = null, string? slug = null) =>
        Kit.QueryAsync(shop.Tenant, shop.Type.Name, measures, groupBy, range, filters, slug: slug);

    /// <summary>Saves a dashboard as <see cref="Shop.Manager"/> and checks it was accepted. Returns its slug.</summary>
    public async Task<string> SaveAsync(Shop shop, string[] roles, object[] tiles, object[]? parameters = null, string? slug = null)
    {
        slug ??= DashboardKit.NewSlug();
        var saved = await DashboardKit.TrySaveAsync(shop.Manager, DashboardKit.Dashboard(slug, roles, tiles, parameters));
        saved.Status.Should().Be(HttpStatusCode.OK, saved.Text);
        return slug;
    }

    public static string Url(string slug, string tile, string query = "") => $"/api/screens/{slug}/tiles/{tile}/data{query}";

    public static async Task<Got> FetchAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, ScreenKit.Ct);
        return new Got(response.StatusCode, await response.Content.ReadAsStringAsync(ScreenKit.Ct), response);
    }

    /// <summary>What <c>POST /api/queries/{slug}/run</c> answers for the caller, as a person who holds <c>manage_queries</c> reads it.</summary>
    public static async Task<JsonElement> RunAsync(HttpClient client, string query, object? body = null)
    {
        var response = await client.PostAsJsonAsync($"/api/queries/{query}/run", body ?? new { }, ScreenKit.Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ScreenKit.Ct));
        return await ScreenKit.BodyAsync(response);
    }

    public static decimal Total(JsonElement answer, string measure = "total") => answer.GetProperty("totals").GetProperty(measure).GetDecimal();

    /// <summary>Changes a stored document of the tenant, and lets the permission cache forget roles when one changed.</summary>
    public async Task ChangeAsync<T>(string tenant, Func<IQuerySession, Task<T?>> find, Action<T> change) where T : class
    {
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        var stored = (await find(session))!;
        change(stored);
        session.Store(stored);
        await session.SaveChangesAsync(ScreenKit.Ct);

        if (typeof(T) == typeof(Role))
        {
            using var scope = fixture.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<IPermissionResolver>().InvalidateAllPermissions();
        }
    }

    public Task ChangeQueryAsync(string tenant, string slug, Action<QueryDefinition> change) =>
        ChangeAsync(tenant, async s => await s.Query<QueryDefinition>().FirstAsync(q => q.Slug == slug, ScreenKit.Ct), change);

    public Task ChangeTypeAsync(string tenant, Guid id, Action<ContentTypeDefinition> change) =>
        ChangeAsync(tenant, async s => await s.LoadAsync<ContentTypeDefinition>(id, ScreenKit.Ct), change);

    public Task ChangeRoleAsync(string tenant, Guid id, Action<Role> change) =>
        ChangeAsync(tenant, async s => await s.LoadAsync<Role>(id, ScreenKit.Ct), change);

    public async Task DeleteTypeAsync(string tenant, Guid id)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        session.Delete<ContentTypeDefinition>(id);
        await session.SaveChangesAsync(ScreenKit.Ct);
    }

    public async Task DeleteQueryAsync(string tenant, string slug)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession(tenant);
        session.DeleteWhere<QueryDefinition>(q => q.Slug == slug);
        await session.SaveChangesAsync(ScreenKit.Ct);
    }

    /// <summary>A key owned by a real member of the tenant, so it is a valid key, and is refused by every screen route since keys reach the content API only. A key whose owner is gone is a 401 before any route.</summary>
    public async Task<HttpClient> ApiKeyAsync(string tenant)
    {
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        var owner = Guid.NewGuid();
        var key = new ApiKey
        {
            Id = Guid.NewGuid(), Name = "tiles", KeyHash = barakoCMS.Infrastructure.Auth.ApiKeyService.Hash(secret), Prefix = secret[..12],
            UserId = owner, TenantSlug = tenant, Scopes = [],
        };
        await using (var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(new User { Id = owner, Username = $"tiles-{owner:n}", Email = $"tiles-{owner:n}@example.com", RoleIds = [] });
            session.Store(new Membership { Id = Guid.NewGuid(), UserId = owner, TenantSlug = tenant, Status = MembershipStatus.Active, RoleIds = [] });
            session.Store(key);
            await session.SaveChangesAsync(ScreenKit.Ct);
        }

        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return client;
    }
}
