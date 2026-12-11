using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>Packages to upgrade between, the call that plans one with a <c>from</c>, and readers for the <c>upgrade</c> block.</summary>
internal static class PackageUpgradeCalls
{
    /// <summary>A package with a header and, when given, a <c>roles</c> and a <c>workflows</c> section.</summary>
    public static Dictionary<string, object> Pack(
        string version, Dictionary<string, object>? roles = null, Dictionary<string, object>? workflows = null, string name = "upgrade-pack")
    {
        var sections = new List<(string, object)>();
        if (roles is not null)
        {
            sections.Add(("roles", roles));
        }

        if (workflows is not null)
        {
            sections.Add(("workflows", workflows));
        }

        return Manifest(name, version, null, [.. sections]);
    }

    /// <summary>A role document written the way an export writes it, so a role the tenant holds as this is equal to it.</summary>
    public static object RoleDoc(string description, string capability = "view_audit_log") =>
        new { description, systemCapabilities = new[] { capability }, requireMfa = false };

    public static object WorkflowDoc(string type, string url) => new
    {
        triggerContentTypes = new[] { type },
        triggerEvents = new[] { "Created" },
        actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = url } } },
    };

    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PlanFromAsync(HttpClient client, object document, object? from)
    {
        var response = await client.PostAsJsonAsync("/api/config/packages/plan", new { document, from }, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response, JsonDocument.Parse(text).RootElement);
    }

    public static JsonElement UpgradeOf(JsonElement body)
    {
        body.TryGetProperty("upgrade", out var upgrade).Should().BeTrue(body.ToString());
        return upgrade;
    }

    public static List<JsonElement> ItemsOf(JsonElement body) => [.. UpgradeOf(body).GetProperty("items").EnumerateArray()];

    /// <summary>The item for a key, or null when none is listed.</summary>
    public static JsonElement? ItemFor(JsonElement body, string section, string key)
    {
        var found = ItemsOf(body).Where(i => i.GetProperty("section").GetString() == section && i.GetProperty("key").GetString() == key).ToList();
        found.Count.Should().BeLessThanOrEqualTo(1, "a key is listed once");
        return found.Count == 0 ? null : found[0];
    }

    public static string Outcome(JsonElement item) => item.GetProperty("outcome").GetString()!;

    public static int KeptIn(JsonElement body, string section) =>
        UpgradeOf(body).GetProperty("kept").TryGetProperty(section, out var count) ? count.GetInt32() : -1;

    public static string TokenOf(JsonElement body) => UpgradeOf(body).GetProperty("token").GetString()!;

    public static List<string> NotesOf(JsonElement body) =>
        [.. UpgradeOf(body).GetProperty("notes").EnumerateArray().Select(n => n.GetString()!)];

    public static List<string> Details(JsonElement item) =>
        [.. item.GetProperty("details").EnumerateArray().Select(d => d.GetString()!)];

    /// <summary>A role the tenant holds, found by name, changed by <paramref name="edit"/> and stored again.</summary>
    public static async Task EditRoleAsync(ConfigCallers callers, string tenant, string name, Action<Role> edit)
    {
        var role = await callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == name && r.TenantSlug == tenant, Ct));
        edit(role!);
        await callers.StoreInTenantAsync(null, role!);
    }

    public static async Task EditWorkflowAsync(ConfigCallers callers, string tenant, string name, Action<WorkflowDefinition> edit)
    {
        var workflow = await callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().SingleAsync(w => w.Name == name, Ct));
        edit(workflow!);
        await callers.StoreInTenantAsync(tenant, workflow!);
    }

    /// <summary>Deletes one document of <paramref name="tenant"/> (the default tenant when null) by id.</summary>
    public static async Task DeleteAsync<T>(IntegrationTestFixture fixture, string? tenant, Guid id) where T : notnull
    {
        var store = fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = tenant is null ? store.LightweightSession() : store.LightweightSession(tenant);
        session.Delete<T>(id);
        await session.SaveChangesAsync(Ct);
    }
}
