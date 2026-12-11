using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Config.Packages;
using barakoCMS.Models;
using FluentAssertions;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;

namespace BarakoCMS.Tests.Features.Config.Packages;

/// <summary>The solution package routes, and a package to send to them.</summary>
internal static class PackageCalls
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>A solution package: version 1 of the config format, a header, and the sections.</summary>
    public static Dictionary<string, object> Manifest(
        string name, string version, object? requires = null, params (string Section, object Body)[] sections)
    {
        var header = new Dictionary<string, object> { ["name"] = name, ["version"] = version, ["title"] = "Blog starter" };
        if (requires is not null)
        {
            header["requires"] = requires;
        }

        var document = new Dictionary<string, object> { ["version"] = 1, ["package"] = header };
        foreach (var (section, body) in sections)
        {
            document[section] = body;
        }

        return document;
    }

    public static (string Section, object Body) TypesSection(params ContentTypeDefinition[] types) =>
        ("contentTypes", types.ToDictionary(t => t.Name, t => (object)t));

    public static (string Section, object Body) RolesSection(params string[] names) =>
        ("roles", names.ToDictionary(n => n, n => (object)new { description = "edits", systemCapabilities = new[] { "view_audit_log" } }));

    /// <summary>A package with one content type and one role, and the names they were given.</summary>
    public static (Dictionary<string, object> Document, string Type, string Role) Sample(string name = "blog-starter", string version = "1.0.0")
    {
        var type = TestNames.Compact("post");
        var role = TestNames.Compact("Editor ");
        return (Manifest(name, version, null, TypesSection(ConfigCallers.Type(type, ("Title", "string"))), RolesSection(role)), type, role);
    }

    /// <summary>The hash a document has, worked out here the way the command line works it out.</summary>
    public static string HashOf(object document) => PackageHash.Of(CanonicalOf(document));

    /// <summary>The canonical JSON a document has, the text its hash is taken over.</summary>
    public static string CanonicalOf(object document)
    {
        PackageHash.TryCanonical(JsonSerializer.SerializeToElement(document, Web), out var canonical).Should().BeTrue();
        return canonical;
    }

    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PackagePlanAsync(HttpClient client, object document)
    {
        var response = await client.PostAsJsonAsync("/api/config/packages/plan", new { document }, Ct);
        return (response, await BodyAsync(response));
    }

    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PackageInstallAsync(
        HttpClient client, object document, string? expectHash, bool allowDestructive = false)
    {
        var response = await client.PostAsJsonAsync("/api/config/packages/install", new { document, expectHash, allowDestructive }, Ct);
        return (response, await BodyAsync(response));
    }

    /// <summary>The way the command line installs: plan first, then install with the hash the plan returned.</summary>
    public static async Task<(HttpResponseMessage Response, JsonElement Body)> PlanThenInstallAsync(HttpClient client, object document)
    {
        var (planned, plan) = await PackagePlanAsync(client, document);
        planned.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, plan.ToString());
        return await PackageInstallAsync(client, document, plan.GetProperty("package").GetProperty("hash").GetString());
    }

    /// <summary>The <c>installed</c> member of <c>GET /api/config/packages</c>, null kept as a null.</summary>
    public static async Task<JsonElement?> InstalledAsync(HttpClient client)
    {
        var response = await client.GetAsync("/api/config/packages", Ct);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        var installed = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("installed");
        return installed.ValueKind == JsonValueKind.Null ? null : installed;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return string.IsNullOrWhiteSpace(text) || text[0] is not ('{' or '[')
            ? JsonDocument.Parse(JsonSerializer.Serialize(new { raw = text })).RootElement
            : JsonDocument.Parse(text).RootElement;
    }
}
