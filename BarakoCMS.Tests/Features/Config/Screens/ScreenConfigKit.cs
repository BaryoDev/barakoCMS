using System.Security.Claims;
using System.Text.Json;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>Tenants, documents and readers for the tests of the <c>screens</c> section of a config document.</summary>
internal sealed class ScreenConfigKit(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ScreenKit Screens { get; } = new(fixture);

    public ConfigCallers Callers { get; } = new(fixture);

    public IntegrationTestFixture Fixture => fixture;

    /// <summary>A tenant with a content type (Title and Notes), a role that reads it, and a platform administrator.</summary>
    public sealed record World(string Tenant, ContentTypeDefinition Type, Role Clerk, HttpClient Admin);

    public async Task<World> WorldAsync()
    {
        var tenant = await Screens.TenantAsync();
        var type = await Screens.TypeAsync(tenant);
        var clerk = await Screens.RoleAsync(tenant, [ScreenKit.Reads(type.Name)]);
        return new World(tenant, type, clerk, await Callers.SuperAdminAsync(tenant));
    }

    /// <summary>A role of the tenant under a name the caller picks, that reads the content type.</summary>
    public async Task<Role> NamedRoleAsync(string tenant, string name, string type)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = name, TenantSlug = tenant, Permissions = [ScreenKit.Reads(type)] };
        await Callers.StoreInTenantAsync(null, role);
        return role;
    }

    /// <summary>The body of a screen as a document holds it and as the save route takes it, less the slug.</summary>
    public static Dictionary<string, object?> Body(
        string type, string[] fields, string[] roles, string kind = "list", int order = 0, string? title = null, object[]? actions = null) => new()
    {
        ["title"] = title ?? "A screen",
        ["kind"] = kind,
        ["contentType"] = type,
        ["fields"] = fields.Select(f => new { name = f }).ToArray(),
        ["actions"] = actions ?? [],
        ["roles"] = roles,
        ["order"] = order,
    };

    /// <summary>The same body with the slug the save route takes in it.</summary>
    public static Dictionary<string, object?> ForRoute(string slug, Dictionary<string, object?> body) => new(body) { ["slug"] = slug };

    public static Dictionary<string, object> Document(params (string Slug, Dictionary<string, object?> Body)[] screens) => new()
    {
        ["version"] = 1,
        ["screens"] = screens.ToDictionary(s => s.Slug, s => (object)s.Body),
    };

    public static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    /// <summary>The lines of one kind a plan holds for a section.</summary>
    public static string[] Lines(JsonElement plan, string kind, string section = "screens") =>
        [.. plan.GetProperty("sections").EnumerateArray()
            .Where(s => s.GetProperty("section").GetString() == section)
            .SelectMany(s => s.GetProperty(kind).EnumerateArray())
            .Select(e => e.GetString()!)];

    public static string[] Errors(JsonElement plan) => Lines(plan, "errors");

    public static string[] Sections(JsonElement plan) =>
        [.. plan.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("section").GetString()!)];

    public async Task<List<ScreenDefinition>> StoredAsync(string tenant) =>
        [.. (await Callers.InTenantAsync(tenant, s => s.Query<ScreenDefinition>().ToListAsync(Ct)))!.OrderBy(s => s.Slug, StringComparer.Ordinal)];

    public async Task<List<AuditEvent>> AuditAsync(string tenant, string actionPrefix = "screen.") =>
        [.. (await Callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant).ToListAsync(Ct)))!
            .Where(e => e.Action.StartsWith(actionPrefix, StringComparison.Ordinal)).OrderBy(e => e.CreatedAt)];

    /// <summary>Stores a screen as the route would have, with the role ids it is for, bypassing every check.</summary>
    public async Task<ScreenDefinition> StoreScreenAsync(
        string tenant, string slug, string type, string[] fields, IEnumerable<Guid> roleIds, string title = "Stored")
    {
        var screen = new ScreenDefinition
        {
            Id = Guid.NewGuid(), Slug = slug, Title = title, Kind = "list", ContentType = type,
            Fields = [.. fields.Select(f => new ScreenField { Name = f })], RoleIds = [.. roleIds.Select(r => r.ToString())],
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        await Callers.StoreInTenantAsync(tenant, screen);
        return screen;
    }

    /// <summary>A scope of the host bound to a tenant, as the import and the seeder make one.</summary>
    public IServiceScope ScopeFor(string tenant) => barakoCMS.Infrastructure.Multitenancy.TenantScopes.CreateScopeForTenant(fixture.Services, tenant);

    /// <summary>
    /// A member of the tenant holding <paramref name="memberRoles"/> there (a platform administrator when none are given),
    /// as a principal an engine run takes.
    /// </summary>
    public async Task<ClaimsPrincipal> PersonAsync(string tenant, params Guid[] memberRoles)
    {
        var id = Guid.NewGuid();
        var held = memberRoles.Length == 0 ? [SystemRoles.SuperAdminRoleId] : memberRoles.ToList();
        await Callers.StoreInTenantAsync(null,
            new User { Id = id, Username = $"scp-{id:n}"[..16], Email = $"scp-{id:n}@example.com", RoleIds = memberRoles.Length == 0 ? held : [] },
            new Membership { Id = Guid.NewGuid(), UserId = id, TenantSlug = tenant, Status = MembershipStatus.Active, RoleIds = held });
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", id.ToString()), new Claim("Username", $"scp-{id:n}"[..16])], "test"));
    }
}
