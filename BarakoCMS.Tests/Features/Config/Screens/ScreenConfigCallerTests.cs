using System.Net;
using System.Text.Json;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Screens;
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

    [Fact]
    public async Task A_principal_key_is_refused_a_document_that_holds_a_screen_and_may_remove_screens()
    {
        var w = await _kit.WorldAsync();
        var kept = await StoreByRouteAsync(w);
        var role = await _kit.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens);
        var bot = await _kit.Screens.PrincipalAsync(w.Tenant, role);
        var keepsIt = new { version = 1, screens = new Dictionary<string, object> { [kept] = Standard(w) } };
        var addsOne = new { version = 1, screens = new Dictionary<string, object> { [NewSlug()] = Standard(w) } };
        var removesAll = new { version = 1, screens = new Dictionary<string, object>() };

        var (planKeep, planKeepBody) = await PlanAsync(bot, keepsIt);
        var (planAdd, planAddBody) = await PlanAsync(bot, addsOne);
        var (applyAdd, applyAddBody) = await ApplyAsync(bot, addsOne);
        var (planRemove, planRemoveBody) = await PlanAsync(bot, removesAll);
        var (applyRefused, _) = await ApplyAsync(bot, removesAll);
        var (applyRemove, applyRemoveBody) = await ApplyAsync(bot, removesAll, allowDestructive: true);

        planKeep.StatusCode.Should().Be(HttpStatusCode.OK, "a plan answers 200 and carries a section's refusal in the section");
        Lines(planKeepBody, "refusals").Should().Equal([ScreenSave.PersonOnlyMessage], "a document that holds a screen is judged for a person, whether or not it changes anything");
        planAdd.StatusCode.Should().Be(HttpStatusCode.OK, planAddBody.ToString());
        Lines(planAddBody, "refusals").Should().Equal([ScreenSave.PersonOnlyMessage]);
        Changes(planAddBody).Should().BeEmpty("a refused plan names no screen");
        planAddBody.ToString().Should().NotContain(kept).And.NotContain("A screen");
        applyAdd.StatusCode.Should().Be(HttpStatusCode.Forbidden, applyAddBody.ToString());
        planRemove.StatusCode.Should().Be(HttpStatusCode.OK, planRemoveBody.ToString());
        Changes(planRemoveBody).Should().Equal([$"screens/{kept} destructive"], "the control: the same key holder plans a removal");
        applyRefused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        applyRemove.StatusCode.Should().Be(HttpStatusCode.OK, applyRemoveBody.ToString());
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
            beforeCommit: async (_, token) => inside.Add((await TryLockAsync(w.Tenant, token), await TryLockAsync(elsewhere, token))));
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
        var changed = Json(new { version = 1, screens = new Dictionary<string, object> { [slug] = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: "Changed") } });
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
        new[] { refusedPlan, refusedApply, refusedRemoval }.Select(r => r.StatusCode).Should().OnlyContain(c => c == 403);
        storedAfterRefusals.Single().Title.Should().Be("A screen", "a holder of manage_config alone created, changed and removed nothing");
        changedByHolder.StatusCode.Should().Be(200);
        removedByHolder.StatusCode.Should().Be(200);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("the control: a holder of manage_screens alone changed and then removed the screen");
    }
}
