using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BarakoCMS.Tests.Features.Screens;
using BarakoCMS.Tests.Features.Screens.Dashboards;
using BarakoCMS.Tests.Features.Tenants;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>A tenant bundle carries a tenant's screens, and an import makes them again for the roles of the new tenant (#1202).</summary>
[Collection("Integration2")]
public class ScreenConfigBundleTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);

    [Fact]
    public async Task A_tenant_bundle_with_a_screen_imports_into_a_new_handle_with_the_new_tenants_role()
    {
        var w = await _kit.WorldAsync();
        var slug = ScreenKit.Slug("bun");
        var saved = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, Body(w.Type.Name, ["Title", "Notes"], [w.Clerk.Name], title: "Front desk")));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var platform = await fixture.CreateClientAsync("SuperAdmin");

        var exported = await platform.GetAsync($"/api/tenants/{w.Tenant}/export", Ct);
        var text = await exported.Content.ReadAsStringAsync(Ct);
        exported.StatusCode.Should().Be(HttpStatusCode.OK, text);
        using var bundle = JsonDocument.Parse(text);
        var handle = $"sb-{Guid.NewGuid():N}"[..16];
        var imported = await platform.PostAsJsonAsync("/api/tenants/import", new { handle, name = "Imported", bundle = bundle.RootElement.Clone() }, Ct);

        var screens = bundle.RootElement.GetProperty("config").GetProperty("screens");
        screens.GetProperty(slug).GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Equal(w.Clerk.Name);
        text.Should().NotContain(w.Clerk.Id.ToString(), "the bundle names the role and never writes its id");
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync(Ct));
        var arrived = (await _kit.StoredAsync(handle)).Single();
        var newRole = await _kit.Callers.InTenantAsync(null, s => s.Query<Role>().SingleAsync(r => r.Name == w.Clerk.Name && r.TenantSlug == handle, Ct));
        arrived.Slug.Should().Be(slug);
        arrived.Title.Should().Be("Front desk");
        newRole!.Id.Should().NotBe(w.Clerk.Id, "the control: the new tenant made its own role");
        arrived.RoleIds.Should().Equal(newRole.Id.ToString());
        (await _kit.StoredAsync(w.Tenant)).Single().RoleIds.Should().Equal([w.Clerk.Id.ToString()], "the source tenant is read, never changed");
    }

    /// <summary>
    /// Saved queries are in no config document, so a dashboard in a bundle names queries the new tenant cannot have. The bundle
    /// carries the dashboard, and the import is refused with the words the save route uses and writes nothing.
    /// </summary>
    [Fact]
    public async Task A_tenant_bundle_carries_a_dashboard_and_its_import_is_refused_since_the_new_tenant_has_no_saved_query()
    {
        var w = await _kit.WorldAsync();
        var totals = await new DashboardKit(fixture).QueryAsync(w.Tenant, w.Type.Name, [new QueryMeasure { Fn = "count", As = "n" }]);
        var slug = ScreenKit.Slug("bun");
        var body = new Dictionary<string, object?>
        {
            ["title"] = "Visits", ["kind"] = "dashboard", ["roles"] = new[] { w.Clerk.Name }, ["order"] = 0,
            ["parameters"] = new[] { DashboardKit.Day("start") }, ["tiles"] = new[] { DashboardKit.Number("visits", totals, "n") },
        };
        var saved = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, body));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var platform = await fixture.CreateClientAsync("SuperAdmin");
        var exported = await platform.GetAsync($"/api/tenants/{w.Tenant}/export", Ct);
        var text = await exported.Content.ReadAsStringAsync(Ct);
        exported.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var withoutIt = JsonNode.Parse(text)!;
        withoutIt["config"]!["screens"]!.AsObject().Remove(slug);
        using var bundle = JsonDocument.Parse(text);
        var (refusedHandle, controlHandle) = ($"sb-{Guid.NewGuid():N}"[..16], $"sb-{Guid.NewGuid():N}"[..16]);

        var refused = await platform.PostAsJsonAsync("/api/tenants/import", new { handle = refusedHandle, name = "Refused", bundle = bundle.RootElement.Clone() }, Ct);
        var refusedBody = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Ct)).RootElement;
        var control = await platform.PostAsJsonAsync("/api/tenants/import", new { handle = controlHandle, name = "Control", bundle = withoutIt }, Ct);

        var dashboard = bundle.RootElement.GetProperty("config").GetProperty("screens").GetProperty(slug);
        dashboard.GetProperty("kind").GetString().Should().Be("dashboard");
        dashboard.GetProperty("tiles").EnumerateArray().Select(t => t.GetProperty("query").GetString()).Should().Equal(totals);
        dashboard.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal("start");
        dashboard.TryGetProperty("contentType", out _).Should().BeFalse();
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        Errors(refusedBody.GetProperty("config")).Should().Equal($"'{slug}': tiles: Tile 'visits': no saved query '{totals}' exists in this tenant.");
        (await _kit.Callers.InTenantAsync(null, s => s.Query<Tenant>().AnyAsync(t => t.Slug == refusedHandle, Ct))).Should().BeFalse("a refused import leaves no tenant");
        (await _kit.StoredAsync(refusedHandle)).Should().BeEmpty("nothing was written");
        control.StatusCode.Should().Be(HttpStatusCode.OK, await control.Content.ReadAsStringAsync(Ct));
        (await _kit.StoredAsync(controlHandle)).Should().BeEmpty("the control: the bundle without the dashboard imports, so it was the tile that was refused");
    }
}
