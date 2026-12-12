using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Screens;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>
/// The screens section for callers that are not a signed-in person, and for the one write a lock covers (#1202).
/// </summary>
[Collection("Integration2")]
public class ScreenConfigCallerTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);

    private static string NewSlug() => ScreenKit.Slug("cfg");

    private static Dictionary<string, object?> Standard(World w) => Body(w.Type.Name, ["Title", "Notes"], [w.Clerk.Name]);

    private async Task<string> StoreByRouteAsync(World w, string? slug = null)
    {
        slug ??= NewSlug();
        var response = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, Standard(w)));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return slug;
    }

    private async Task<bool> TryLockAsync(string tenant, CancellationToken ct)
    {
        await using var connection = fixture.Services.GetRequiredService<IDocumentStore>().Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("select pg_try_advisory_xact_lock(hashtextextended(@name, 0))", (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        command.Parameters.AddWithValue("name", $"barakocms:screens:{tenant}");
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    // ----- a key that acts as a service principal has no person behind it -----

    /// <summary>A caller as a principal key's claims make one: no UserId, and the capabilities its roles carry.</summary>
    private static ConfigCaller NotAPerson(string tenant, params string[] capabilities) =>
        ConfigCaller.ForUser(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("Username", "principal:cfg-bot"),
            new Claim(ApiKeyAuthenticationHandler.PrincipalClaim, Guid.NewGuid().ToString()),
            new Claim("tenant", tenant),
            .. capabilities.Select(c => new Claim(ApiKeyAuthenticationHandler.PrincipalCapabilityClaim, c)),
        ], ApiKeyAuthenticationHandler.SchemeName)));

    [Fact]
    public async Task A_principal_key_gets_403_from_every_config_route_whatever_the_document_holds()
    {
        var w = await _kit.WorldAsync();
        var kept = await StoreByRouteAsync(w);
        var role = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens);
        var bot = await _kit.Screens.PrincipalAsync(w.Tenant, role);
        var person = await _kit.Screens.ClientAsync(w.Tenant, role);
        var posted = NewSlug();
        var marker = TestNames.Compact("Marker ");
        var addsOne = new { version = 1, screens = new Dictionary<string, object> { [posted] = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: marker) } };
        var removesAll = new { version = 1, screens = new Dictionary<string, object>() };
        var withoutScreens = new { version = 1 };

        var (export, exportBody) = await ExportAsync(bot, "screens");
        var refused = new[]
        {
            await PlanAsync(bot, addsOne),
            await PlanAsync(bot, removesAll),
            await PlanAsync(bot, withoutScreens),
            await ApplyAsync(bot, addsOne),
            await ApplyAsync(bot, removesAll, allowDestructive: true),
            await ApplyAsync(bot, withoutScreens),
        };
        var (control, controlBody) = await PlanAsync(person, addsOne);

        export.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the config routes take a person's UserId claim, which a principal key does not carry");
        exportBody.ToString().Should().NotContain(kept);
        foreach (var (response, body) in refused)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the route refuses the key before the engine reads the document");
            body.ToString().Should().NotContain(posted).And.NotContain(marker).And.NotContain(kept);
        }

        control.StatusCode.Should().Be(HttpStatusCode.OK, "the control: a person holding the same role plans the same document");
        Changes(controlBody).Should().Equal([$"screens/{posted} create", $"screens/{kept} destructive"]);
        (await _kit.StoredAsync(w.Tenant)).Select(s => s.Slug).Should().Equal([kept], "no call of the key wrote or removed a screen");
    }

    [Fact]
    public async Task A_caller_that_is_not_a_person_gets_the_refusal_in_the_plans_section_and_403_from_the_apply_and_may_remove_screens()
    {
        var w = await _kit.WorldAsync();
        var kept = await StoreByRouteAsync(w);
        var posted = NewSlug();
        var marker = TestNames.Compact("Marker ");
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var bot = NotAPerson(w.Tenant, SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens);
        var keepsIt = Json(new { version = 1, screens = new Dictionary<string, object> { [kept] = Standard(w) } });
        var addsOne = Json(new { version = 1, screens = new Dictionary<string, object> { [posted] = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: marker) } });
        var removesAll = Json(new { version = 1, screens = new Dictionary<string, object>() });

        var planKeep = await engine.RunAsync(keepsIt, bot, apply: false, allowDestructive: false, Ct);
        var planAdd = await engine.RunAsync(addsOne, bot, apply: false, allowDestructive: false, Ct);
        var applyAdd = await engine.RunAsync(addsOne, bot, apply: true, allowDestructive: false, Ct);
        var storedAfterRefusals = await _kit.StoredAsync(w.Tenant);
        var planRemove = await engine.RunAsync(removesAll, bot, apply: false, allowDestructive: false, Ct);
        var applyRefused = await engine.RunAsync(removesAll, bot, apply: true, allowDestructive: false, Ct);
        var applyRemove = await engine.RunAsync(removesAll, bot, apply: true, allowDestructive: true, Ct);

        planKeep.StatusCode.Should().Be(200, "a plan answers 200 and carries a section's refusal in the section");
        Lines(Json(planKeep.Response), "refusals").Should().Equal([ScreenSave.PersonOnlyMessage], "a document that holds a screen is judged for a person, whether or not it changes anything");
        planAdd.StatusCode.Should().Be(200);
        Lines(Json(planAdd.Response), "refusals").Should().Equal([ScreenSave.PersonOnlyMessage]);
        Changes(Json(planAdd.Response)).Should().BeEmpty("a refused plan names no screen");
        foreach (var refusal in new[] { planAdd, applyAdd })
        {
            Json(refusal.Response).ToString().Should().NotContain(posted).And.NotContain(marker).And.NotContain(kept);
        }

        applyAdd.StatusCode.Should().Be(403);
        Lines(Json(applyAdd.Response), "refusals").Should().Equal([ScreenSave.PersonOnlyMessage]);
        storedAfterRefusals.Select(s => s.Slug).Should().Equal([kept], "the refused apply wrote nothing");
        planRemove.StatusCode.Should().Be(200);
        Changes(Json(planRemove.Response)).Should().Equal([$"screens/{kept} destructive"], "a document that holds no screen needs no person");
        applyRefused.StatusCode.Should().Be(409);
        applyRemove.StatusCode.Should().Be(200, applyRemove.Response.Errors.Concat(applyRemove.Response.Sections.SelectMany(s => s.Errors.Concat(s.Refusals))).FirstOrDefault());
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty();
    }

    // ----- the lock -----

    [Fact]
    public async Task An_apply_holds_the_tenants_screens_lock_until_it_commits_and_no_other_tenants()
    {
        var w = await _kit.WorldAsync();
        var elsewhere = await _kit.Screens.TenantAsync();
        var person = await _kit.PersonAsync(w.Tenant);
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var document = Json(new { version = 1, screens = new Dictionary<string, object> { [NewSlug()] = Standard(w) } });
        var inside = new List<(bool Own, bool Other)>();

        var result = await engine.RunAsync(document, ConfigCaller.ForUser(person), apply: true, allowDestructive: false, Ct,
            beforeCommit: async (_, _, token) =>
            {
                inside.Add((await TryLockAsync(w.Tenant, token), await TryLockAsync(elsewhere, token)));
                return [];
            });
        var after = await TryLockAsync(w.Tenant, Ct);

        result.StatusCode.Should().Be(200, result.Response.Errors.Concat(result.Response.Sections.SelectMany(s => s.Errors)).FirstOrDefault());
        inside.Should().Equal([(false, true)], "the apply holds this tenant's lock before it commits, and another tenant's is free");
        after.Should().BeTrue("the control: the lock is released once the apply has committed");
    }

    // ----- a seed file -----

    [Fact]
    public async Task A_seed_file_names_the_screens_section_as_skipped_and_applies_the_rest()
    {
        var w = await _kit.WorldAsync();
        var role = TestNames.Compact("Seeded ");
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var document = Json(new
        {
            version = 1,
            roles = new Dictionary<string, object> { [role] = new { description = "from the seed" } },
            screens = new Dictionary<string, object> { [NewSlug()] = Standard(w) },
        });

        var (result, skipped) = await engine.ApplyAsHostAsync(document, Ct);

        result.StatusCode.Should().Be(200);
        skipped.Should().Equal(["screens: written for a signed-in caller, so it is applied with POST /api/config/apply"]);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty();
        (await _kit.Callers.InTenantAsync(null, s => s.Query<Role>().AnyAsync(r => r.Name == role && r.TenantSlug == w.Tenant, Ct)))
            .Should().BeTrue("the control: the other section of the same file was applied");
    }

    // ----- the capability, with each of the two held without the other -----

    [Fact]
    public async Task The_engine_asks_for_manage_screens_to_read_and_write_the_section_and_manage_config_alone_is_not_enough()
    {
        var w = await _kit.WorldAsync();
        var slug = await StoreByRouteAsync(w);
        var screensOnly = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageScreens);
        var configOnly = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig);
        var marker = TestNames.Compact("Marker ");
        var changed = Json(new { version = 1, screens = new Dictionary<string, object> { [slug] = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: marker) } });
        var removed = Json(new { version = 1, screens = new Dictionary<string, object>() });
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var holder = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant, screensOnly.Id));
        var lacking = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant, configOnly.Id));

        var seen = await engine.ExportAsync(holder, ["screens"], Ct);
        var hidden = await engine.ExportAsync(lacking, ["screens"], Ct);
        var refusedPlan = await engine.RunAsync(changed, lacking, apply: false, allowDestructive: false, Ct);
        var refusedApply = await engine.RunAsync(changed, lacking, apply: true, allowDestructive: false, Ct);
        var refusedRemoval = await engine.RunAsync(removed, lacking, apply: true, allowDestructive: true, Ct);
        var storedAfterRefusals = await _kit.StoredAsync(w.Tenant);
        var changedByHolder = await engine.RunAsync(changed, holder, apply: true, allowDestructive: false, Ct);
        var removedByHolder = await engine.RunAsync(removed, holder, apply: true, allowDestructive: true, Ct);

        seen.Withheld.Should().BeEmpty();
        seen.Sections.Keys.Should().Contain("screens", "the control: a holder of manage_screens alone reads the section");
        hidden.Withheld.Should().Equal("screens");
        hidden.Sections.Keys.Should().NotContain("screens");
        foreach (var refused in new[] { refusedPlan, refusedApply, refusedRemoval })
        {
            refused.StatusCode.Should().Be(403, "the engine refuses before any section is planned, a plan included");
            refused.Response.Refusals.Should().Equal(["The 'screens' section needs the 'manage_screens' capability, which this caller is missing."]);
            refused.Response.Sections.Should().BeEmpty();
            Json(refused.Response).ToString().Should().NotContain(slug).And.NotContain(marker);
        }

        storedAfterRefusals.Single().Title.Should().Be("A screen", "a holder of manage_config alone created, changed and removed nothing");
        changedByHolder.StatusCode.Should().Be(200);
        removedByHolder.StatusCode.Should().Be(200);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("the control: a holder of manage_screens alone changed and then removed the screen");
    }
}
