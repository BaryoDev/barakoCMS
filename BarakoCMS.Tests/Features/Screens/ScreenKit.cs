using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>
/// Tenants, content types, roles and callers for the screen tests. Every test works in a tenant of
/// its own, so the screens it stores never count toward another test's limit of 100.
/// </summary>
internal sealed class ScreenKit(IntegrationTestFixture fixture)
{
    private readonly ConfigCallers _callers = new(fixture);

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public IntegrationTestFixture Fixture => fixture;

    public Task<string> TenantAsync() => _callers.TenantAsync();

    public static FieldDefinition Field(
        string name, SensitivityLevel level = SensitivityLevel.Public, params string[] visibleToRoles) => new()
    {
        Name = name,
        DisplayName = name,
        Type = "string",
        Sensitivity = level,
        VisibleToRoles = [.. visibleToRoles],
    };

    /// <summary>A content type of a new name in the tenant, holding Title, Notes and the fields given.</summary>
    public async Task<ContentTypeDefinition> TypeAsync(string tenant, params FieldDefinition[] more)
    {
        var name = TestNames.Compact("scr");
        var type = new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = name,
            Fields = [Field("Title"), Field("Notes"), .. more],
        };
        await _callers.StoreInTenantAsync(tenant, type);
        return type;
    }

    public static ContentTypePermission Reads(string type, params string[] readable) => new()
    {
        ContentTypeSlug = type,
        Read = new PermissionRule { Enabled = true, ReadableFields = readable.Length == 0 ? null : [.. readable] },
    };

    /// <summary>A role of the tenant with these permissions and capabilities, under a name nobody else uses.</summary>
    public async Task<Role> RoleAsync(string tenant, IEnumerable<ContentTypePermission>? permissions = null, params string[] capabilities)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"scr-role-{Guid.NewGuid():n}",
            TenantSlug = tenant,
            Permissions = [.. permissions ?? []],
            SystemCapabilities = [.. capabilities],
        };
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role;
    }

    /// <summary>A role that holds the capability to manage screens and nothing else.</summary>
    public Task<Role> ManagerRoleAsync(string tenant, params string[] more) =>
        RoleAsync(tenant, null, [SystemCapabilities.ManageScreens, .. more]);

    /// <summary>A signed-in member of the tenant holding these roles there.</summary>
    public Task<HttpClient> ClientAsync(string tenant, params Role[] roles) =>
        _callers.ClientAsync(tenant, [], roles.Select(r => r.Id).ToArray());

    /// <summary>A service principal of the tenant holding this role, with a key that acts as it.</summary>
    public async Task<HttpClient> PrincipalAsync(string tenant, Role role)
    {
        var principal = new ServicePrincipal { Id = Guid.NewGuid(), TenantSlug = tenant, Name = $"scr-bot-{Guid.NewGuid():n}"[..20], RoleIds = [role.Id] };
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        var key = new ApiKey
        {
            Id = Guid.NewGuid(),
            Name = "screens",
            KeyHash = ApiKeyService.Hash(secret),
            Prefix = secret[..12],
            UserId = Guid.NewGuid(),
            ServicePrincipalId = principal.Id,
            TenantSlug = tenant,
            Scopes = [],
        };
        await using (var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            session.Store(principal);
            session.Store(key);
            await session.SaveChangesAsync(Ct);
        }

        var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
        return client;
    }

    public async Task<HttpClient> ManagerAsync(string tenant, params string[] more) =>
        await ClientAsync(tenant, await ManagerRoleAsync(tenant, more));

    public static object Screen(
        string slug, string type, string[] fields, string[] roles, object[]? actions = null,
        string kind = "list", int order = 0, string? title = null) => new
    {
        slug,
        title = title ?? slug,
        kind,
        contentType = type,
        fields = fields.Select(f => new { name = f }).ToArray(),
        actions = actions ?? [],
        roles,
        order,
    };

    public static object Action(string name, string kind, string target) => new { name, label = name, kind, target };

    public static string Slug(string prefix = "scr") => TestNames.Slug(prefix);

    public static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return text.Length > 0 && text[0] is '{' or '['
            ? JsonDocument.Parse(text).RootElement.Clone()
            : JsonDocument.Parse(JsonSerializer.Serialize(new { raw = text })).RootElement.Clone();
    }

    public static async Task<HttpResponseMessage> SaveAsync(HttpClient client, object screen) =>
        await client.PostAsJsonAsync("/api/screens", screen, Ct);

    public static async Task<HttpResponseMessage> ReplaceAsync(HttpClient client, string slug, object screen) =>
        await client.PutAsJsonAsync($"/api/screens/{slug}", screen, Ct);

    /// <summary>The slugs of a list answer, in the order the answer gives them.</summary>
    public static List<string> Slugs(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()!).ToList();

    public Task StoreAsync(string tenant, params object[] documents) => _callers.StoreInTenantAsync(tenant, documents);

    public Task<T?> ReadAsync<T>(string tenant, Func<IQuerySession, Task<T>> read) => _callers.InTenantAsync(tenant, read);
}
