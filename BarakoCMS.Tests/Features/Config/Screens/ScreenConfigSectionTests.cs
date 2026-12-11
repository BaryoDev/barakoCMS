using System.Net;
using System.Text.Json;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>
/// The <c>screens</c> section of a config document (#1202): what an export writes, what a plan reports,
/// what an apply stores, and that a document without the section leaves screens alone.
/// </summary>
[Collection("Integration1")]
public class ScreenConfigSectionTests(IntegrationTestFixture fixture)
{
    private readonly ScreenConfigKit _kit = new(fixture);

    private static string NewSlug() => ScreenKit.Slug("cfg");

    private static Dictionary<string, object?> Standard(ScreenConfigKit.World w, string title = "A screen", string[]? roles = null) =>
        Body(w.Type.Name, ["Title", "Notes"], roles ?? [w.Clerk.Name], title: title);

    /// <summary>Saves a screen through the route, as the person behind <paramref name="w"/>.Admin.</summary>
    private static async Task SaveByRouteAsync(ScreenConfigKit.World w, string slug, Dictionary<string, object?> body)
    {
        var response = await ScreenKit.SaveAsync(w.Admin, ForRoute(slug, body));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    private static string[] Names(JsonElement section) => [.. section.EnumerateObject().Select(p => p.Name)];

    // ----- export -----

    [Fact]
    public async Task Export_leaves_out_screens_when_the_tenant_has_none_and_writes_them_when_it_has_some()
    {
        var w = await _kit.WorldAsync();

        var (_, none) = await ExportAsync(w.Admin);
        var (_, named) = await ExportAsync(w.Admin, "screens");

        Names(none).Should().Contain("version", "the export is not empty, it just has no screens").And.NotContain("screens");
        Names(named).Should().Contain("version").And.NotContain("screens", "asking for the section by name does not make an empty one");

        var slug = NewSlug();
        await SaveByRouteAsync(w, slug, Standard(w));
        var (_, some) = await ExportAsync(w.Admin);

        Names(some.GetProperty("screens")).Should().Equal(slug);
    }

    [Fact]
    public async Task Export_names_roles_and_never_writes_a_role_id()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        await SaveByRouteAsync(w, slug, Standard(w, roles: [w.Clerk.Id.ToString()]));

        var (_, export) = await ExportAsync(w.Admin);

        var stored = (await _kit.StoredAsync(w.Tenant)).Single();
        stored.RoleIds.Should().Equal([w.Clerk.Id.ToString()], "the control: the screen holds the role by id");
        export.GetProperty("screens").GetProperty(slug).GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Equal(w.Clerk.Name);
        export.GetRawText().Should().NotContainEquivalentOf(w.Clerk.Id.ToString());
    }

    [Fact]
    public async Task A_stale_stored_screen_is_exported_as_stored_and_the_document_that_carries_it_back_is_refused()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        await _kit.StoreScreenAsync(w.Tenant, slug, w.Type.Name, ["Title", "Gone"], [w.Clerk.Id]);

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var exported = export.GetProperty("screens").GetProperty(slug).GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()).ToList();
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });

        exported.Should().Equal("Title", "Gone");
        Errors(plan).Should().Equal([$"'{slug}': fields: 'Gone' is not a field of the content type '{w.Type.Name}'."]);
    }

    [Fact]
    public async Task A_screen_whose_only_roles_are_gone_is_a_gap_and_not_exported()
    {
        var w = await _kit.WorldAsync();
        var gone = await _kit.Screens.RoleAsync(w.Tenant, [ScreenKit.Reads(w.Type.Name)]);
        var (alive, orphan) = (NewSlug(), NewSlug());
        await SaveByRouteAsync(w, alive, Standard(w, roles: [w.Clerk.Name, gone.Name]));
        await SaveByRouteAsync(w, orphan, Standard(w, roles: [gone.Name]));
        gone.DeletedAt = DateTime.UtcNow;
        await _kit.Callers.StoreInTenantAsync(null, gone);

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });
        var member = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);
        var seen = ScreenKit.Slugs(await ScreenKit.BodyAsync(await member.GetAsync("/api/screens", Ct)));
        var all = ScreenKit.Slugs(await ScreenKit.BodyAsync(await w.Admin.GetAsync("/api/screens?all=true", Ct)));

        Names(export.GetProperty("screens")).Should().Equal(alive);
        export.GetProperty("screens").GetProperty(alive).GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Equal(w.Clerk.Name);
        var gaps = export.GetProperty("gaps").GetProperty("screens").EnumerateArray().Select(g => g.GetString()!).ToList();
        gaps.Should().HaveCount(2);
        gaps.Should().ContainSingle(g => g.StartsWith($"'{orphan}':") && g.Contains("every role"));
        gaps.Should().ContainSingle(g => g.StartsWith($"'{alive}':") && g.Contains("1 of the roles"));
        Changes(plan).Should().Equal([$"screens/{orphan} destructive"], "a role that is gone is never a difference, and the screen the export left out is the document's removal");
        seen.Should().Equal(alive);
        all.Should().BeEquivalentTo([alive, orphan], "a screen with only deleted roles is invisible to members, and a manager still sees it");

        // The export leaves the orphan out, so applying it back plans its removal, and that needs consent.
        var back = new { version = 1, screens = export.GetProperty("screens") };
        var (blocked, blockedBody) = await ApplyAsync(w.Admin, back);
        var keptWithoutConsent = await _kit.StoredAsync(w.Tenant);
        var (allowed, allowedBody) = await ApplyAsync(w.Admin, back, allowDestructive: true);

        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, blockedBody.ToString());
        keptWithoutConsent.Select(x => x.Slug).Should().BeEquivalentTo([alive, orphan], "nothing is deleted without allowDestructive");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        (await _kit.StoredAsync(w.Tenant)).Select(x => x.Slug).Should().Equal(alive);
    }

    [Fact]
    public async Task A_role_that_shares_its_name_with_a_platform_role_is_exported_by_id_and_applies_back_to_nothing()
    {
        var w = await _kit.WorldAsync();
        var name = TestNames.Compact("Editor ");
        var own = await _kit.NamedRoleAsync(w.Tenant, name, w.Type.Name);
        var platform = new Role { Id = Guid.NewGuid(), Name = name, IsPlatform = true, Permissions = [ScreenKit.Reads(w.Type.Name)] };
        await _kit.Callers.StoreInTenantAsync(null, platform);
        var (viaPlatform, viaOwn, plain) = (NewSlug(), NewSlug(), NewSlug());
        await _kit.StoreScreenAsync(w.Tenant, viaPlatform, w.Type.Name, ["Title"], [platform.Id]);
        await _kit.StoreScreenAsync(w.Tenant, viaOwn, w.Type.Name, ["Title"], [own.Id]);
        await _kit.StoreScreenAsync(w.Tenant, plain, w.Type.Name, ["Title"], [w.Clerk.Id]);

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });

        string[] RolesOf(string slug) => [.. export.GetProperty("screens").GetProperty(slug).GetProperty("roles").EnumerateArray().Select(r => r.GetString()!)];
        RolesOf(viaPlatform).Should().Equal([platform.Id.ToString()], "the name would resolve to the tenant's own role, so the platform role is written as its id");
        RolesOf(viaOwn).Should().Equal(name);
        RolesOf(plain).Should().Equal(w.Clerk.Name);
        var gaps = export.GetProperty("gaps").GetProperty("screens").EnumerateArray().Select(g => g.GetString()!).ToList();
        gaps.Should().ContainSingle().Which.Should().StartWith($"'{viaPlatform}':").And.Contain("does not find this role").And.Contain("valid on this server only")
            .And.NotContain("this tenant", "the id of a platform role holds in every tenant of this server");
        Errors(plan).Should().BeEmpty();
        Changes(plan).Should().BeEmpty("an export applied back to the same tenant changes nothing, for the platform role and for the tenant's own");
    }

    [Fact]
    public async Task A_role_whose_name_an_apply_would_trim_or_read_as_an_id_is_exported_by_id_and_applies_back_to_nothing()
    {
        var w = await _kit.WorldAsync();
        var padded = await _kit.NamedRoleAsync(w.Tenant, $" {TestNames.Compact("Padded")} ", w.Type.Name);
        var idLike = await _kit.NamedRoleAsync(w.Tenant, Guid.NewGuid().ToString(), w.Type.Name);
        var (viaPadded, viaIdLike, plain) = (NewSlug(), NewSlug(), NewSlug());
        await _kit.StoreScreenAsync(w.Tenant, viaPadded, w.Type.Name, ["Title"], [padded.Id]);
        await _kit.StoreScreenAsync(w.Tenant, viaIdLike, w.Type.Name, ["Title"], [idLike.Id]);
        await _kit.StoreScreenAsync(w.Tenant, plain, w.Type.Name, ["Title"], [w.Clerk.Id]);

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });

        string[] RolesOf(string slug) => [.. export.GetProperty("screens").GetProperty(slug).GetProperty("roles").EnumerateArray().Select(r => r.GetString()!)];
        RolesOf(viaPadded).Should().Equal([padded.Id.ToString()], "an apply trims an entry, so the name with spaces would find no role");
        RolesOf(viaIdLike).Should().Equal([idLike.Id.ToString()], "an apply reads an entry that parses as a GUID as an id, so the name would find another role or none");
        RolesOf(plain).Should().Equal([w.Clerk.Name], "the control: an ordinary name is still written as a name");
        var gaps = export.GetProperty("gaps").GetProperty("screens").EnumerateArray().Select(g => g.GetString()!).ToList();
        gaps.Should().HaveCount(2);
        gaps.Should().ContainSingle(g => g.StartsWith($"'{viaPadded}':") && g.Contains("valid in this tenant only") && !g.Contains("server only"));
        gaps.Should().ContainSingle(g => g.StartsWith($"'{viaIdLike}':") && g.Contains("valid in this tenant only") && !g.Contains("server only"));
        Errors(plan).Should().BeEmpty();
        Changes(plan).Should().BeEmpty("an export applied back to the same tenant changes nothing");
    }

    [Fact]
    public async Task A_role_whose_name_the_save_route_refuses_is_exported_by_id_and_applies_back_to_nothing()
    {
        var w = await _kit.WorldAsync();
        var longName = TestNames.Compact("Long") + new string('x', 100);
        var bellName = $"{TestNames.Compact("Bell")}\u0007desk";
        var tooLong = await _kit.NamedRoleAsync(w.Tenant, longName, w.Type.Name);
        var withBell = await _kit.NamedRoleAsync(w.Tenant, bellName, w.Type.Name);
        var (viaLong, viaBell, plain) = (NewSlug(), NewSlug(), NewSlug());
        await _kit.StoreScreenAsync(w.Tenant, viaLong, w.Type.Name, ["Title"], [tooLong.Id]);
        await _kit.StoreScreenAsync(w.Tenant, viaBell, w.Type.Name, ["Title"], [withBell.Id]);
        await _kit.StoreScreenAsync(w.Tenant, plain, w.Type.Name, ["Title"], [w.Clerk.Id]);

        var (_, byName) = await PlanAsync(w.Admin, new
        {
            version = 1,
            screens = new Dictionary<string, object> { [viaLong] = Body(w.Type.Name, ["Title"], [longName]), [viaBell] = Body(w.Type.Name, ["Title"], [bellName]) },
        });
        var (_, export) = await ExportAsync(w.Admin, "screens");
        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });

        const string refused = "roles: A role is named by 1 to 100 characters with no control or format characters.";
        Errors(byName).Should().BeEquivalentTo([$"'{viaLong}': {refused}", $"'{viaBell}': {refused}"], "the control: a document that names either role is refused");
        string[] RolesOf(string slug) => [.. export.GetProperty("screens").GetProperty(slug).GetProperty("roles").EnumerateArray().Select(r => r.GetString()!)];
        RolesOf(viaLong).Should().Equal([tooLong.Id.ToString()], "an apply refuses a name over 100 characters");
        RolesOf(viaBell).Should().Equal([withBell.Id.ToString()], "an apply refuses a name with a control character");
        RolesOf(plain).Should().Equal([w.Clerk.Name], "the control: an ordinary name is still written as a name");
        var gaps = export.GetProperty("gaps").GetProperty("screens").EnumerateArray().Select(g => g.GetString()!).ToList();
        gaps.Should().HaveCount(2);
        var (longQuoted, bellQuoted) = ($"'{viaLong}': the role '{longName[..100]}...' ", $"'{viaBell}': the role '{bellName.Replace('\u0007', '?')}' ");
        gaps.Should().ContainSingle(g => g.StartsWith(longQuoted) && g.Contains("valid in this tenant only"));
        gaps.Should().ContainSingle(g => g.StartsWith(bellQuoted) && g.Contains("valid in this tenant only"));
        Errors(plan).Should().BeEmpty();
        Changes(plan).Should().BeEmpty("an export applied back to the same tenant changes nothing");
    }

    [Fact]
    public async Task A_tenant_whose_only_screen_has_no_live_role_exports_an_empty_section_and_says_why()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        await _kit.StoreScreenAsync(w.Tenant, slug, w.Type.Name, ["Title"], [Guid.NewGuid()]);

        var (_, export) = await ExportAsync(w.Admin, "screens");

        export.GetProperty("screens").EnumerateObject().Should().BeEmpty();
        export.GetProperty("gaps").GetProperty("screens").EnumerateArray().Should().ContainSingle().Which.GetString().Should().StartWith($"'{slug}':");
    }

    // ----- a document without the section -----

    [Fact]
    public async Task A_document_without_screens_leaves_every_stored_screen_alone()
    {
        var w = await _kit.WorldAsync();
        var (first, second) = (NewSlug(), NewSlug());
        await _kit.StoreScreenAsync(w.Tenant, first, w.Type.Name, ["Title"], [w.Clerk.Id]);
        await _kit.StoreScreenAsync(w.Tenant, second, w.Type.Name, ["Notes"], [w.Clerk.Id]);
        var before = await _kit.StoredAsync(w.Tenant);
        var role = TestNames.Compact("Desk ");
        var document = new { version = 1, roles = new Dictionary<string, object> { [role] = RoleDoc("new") } };

        var (_, plan) = await PlanAsync(w.Admin, document);
        var (applied, body) = await ApplyAsync(w.Admin, document);

        before.Should().HaveCount(2);
        Sections(plan).Should().Equal("roles");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeTrue();
        var after = await _kit.StoredAsync(w.Tenant);
        after.Select(s => (s.Slug, s.UpdatedAt)).Should().Equal(before.Select(s => (s.Slug, s.UpdatedAt)));
        (await _kit.AuditAsync(w.Tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_document_that_removes_a_field_a_screen_names_is_refused_and_one_without_screens_leaves_the_stale_screen_alone()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        await SaveByRouteAsync(w, slug, Standard(w));
        object WithoutNotes() => new Dictionary<string, object> { [w.Type.Name] = TypeDoc(w.Type.Name, "Title") };
        var asStored = new Dictionary<string, object> { [slug] = Standard(w) };

        var (_, refused) = await PlanAsync(w.Admin, new { version = 1, contentTypes = WithoutNotes(), screens = asStored });
        var (applied, appliedBody) = await ApplyAsync(w.Admin, new { version = 1, contentTypes = WithoutNotes(), screens = asStored }, allowDestructive: true);
        var (_, control) = await PlanAsync(w.Admin, new
        {
            version = 1, contentTypes = WithoutNotes(),
            screens = new Dictionary<string, object> { [slug] = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: "A screen") },
        });
        var (_, without) = await PlanAsync(w.Admin, new { version = 1, contentTypes = WithoutNotes() });

        Errors(refused).Should().Equal([$"'{slug}': fields: 'Notes' is not a field of the content type '{w.Type.Name}'."]);
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest, appliedBody.ToString());
        Lines(control, "errors").Should().BeEmpty("the control: with the field left out of the screen too, the document plans");
        Changes(control).Should().NotBeEmpty();
        Sections(without).Should().Equal("contentTypes");
        Lines(without, "errors", "contentTypes").Should().BeEmpty();
        (await _kit.StoredAsync(w.Tenant)).Single().Fields.Select(f => f.Name).Should().Equal("Title", "Notes");
    }

    // ----- roles, tenants and the order of sections -----

    [Fact]
    public async Task A_screen_exported_from_one_tenant_applies_in_another_with_that_tenants_role_ids()
    {
        var (role, type) = (TestNames.Compact("Desk "), TestNames.Compact("visit"));
        async Task<(string Tenant, Role Role, HttpClient Admin)> SideAsync()
        {
            var tenant = await _kit.Screens.TenantAsync();
            await _kit.Callers.StoreInTenantAsync(tenant, Type(type, ("Title", "string"), ("Notes", "string")));
            return (tenant, await _kit.NamedRoleAsync(tenant, role, type), await _kit.Callers.SuperAdminAsync(tenant));
        }

        var (source, target) = (await SideAsync(), await SideAsync());
        var slug = NewSlug();
        var saved = await ScreenKit.SaveAsync(source.Admin, ForRoute(slug, Body(type, ["Title"], [role])));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var (_, export) = await ExportAsync(source.Admin, "screens");

        var (applied, body) = await ApplyAsync(target.Admin, new { version = 1, screens = export.GetProperty("screens") });

        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        source.Role.Id.Should().NotBe(target.Role.Id, "the control: the same name is two roles");
        (await _kit.StoredAsync(source.Tenant)).Single().RoleIds.Should().Equal(source.Role.Id.ToString());
        (await _kit.StoredAsync(target.Tenant)).Single().RoleIds.Should().Equal(target.Role.Id.ToString());
    }

    [Fact]
    public async Task Applying_the_export_back_plans_nothing()
    {
        var w = await _kit.WorldAsync();
        var (spelled, orphaned) = (NewSlug(), NewSlug());
        var padded = Body(w.Type.Name.ToUpperInvariant(), ["title", "NOTES"], [w.Clerk.Name], title: "Spelled", order: 3);
        await SaveByRouteAsync(w, spelled, padded);
        await _kit.StoreScreenAsync(w.Tenant, orphaned, w.Type.Name, ["Title"], [w.Clerk.Id, Guid.NewGuid()]);

        var (_, export) = await ExportAsync(w.Admin, "screens");
        var (_, again) = await PlanAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });
        var (_, loose) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [spelled] = padded, [orphaned] = Body(w.Type.Name, ["TITLE"], [w.Clerk.Name], title: "Stored") } });
        var (applied, body) = await ApplyAsync(w.Admin, new { version = 1, screens = export.GetProperty("screens") });

        Names(export.GetProperty("screens")).Should().BeEquivalentTo([spelled, orphaned]);
        export.GetProperty("screens").GetProperty(spelled).GetProperty("contentType").GetString().Should().Be(w.Type.Name, "an export writes the type as the type spells it");
        Sections(again).Should().Equal("screens");
        Changes(again).Should().BeEmpty();
        Changes(loose).Should().BeEmpty("a document may spell the type and its fields in any case, and a role id that names nobody is not a difference");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("isEmpty").GetBoolean().Should().BeTrue();
        (await _kit.StoredAsync(w.Tenant)).Single(s => s.Slug == orphaned).RoleIds.Should().HaveCount(2, "nothing was written");
    }

    [Fact]
    public async Task A_screen_naming_a_role_the_tenant_lacks_is_a_section_error_and_writes_nothing()
    {
        var w = await _kit.WorldAsync();
        var (fine, broken) = (NewSlug(), NewSlug());
        object Document(string role) => new
        {
            version = 1,
            screens = new Dictionary<string, object> { [fine] = Standard(w), [broken] = Standard(w, roles: [role]) },
        };

        var (_, plan) = await PlanAsync(w.Admin, Document("Ghost Role"));
        var (refused, body) = await ApplyAsync(w.Admin, Document("Ghost Role"));
        var storedAfterRefusal = await _kit.StoredAsync(w.Tenant);
        var rowsAfterRefusal = await _kit.AuditAsync(w.Tenant);
        var (accepted, controlBody) = await ApplyAsync(w.Admin, Document(w.Clerk.Name));

        Errors(plan).Should().Equal([$"'{broken}': roles: No role 'Ghost Role' exists in this tenant."]);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        storedAfterRefusal.Should().BeEmpty("the screen that is fine is not stored either");
        rowsAfterRefusal.Should().BeEmpty();
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, controlBody.ToString());
        (await _kit.StoredAsync(w.Tenant)).Select(s => s.Slug).Should().BeEquivalentTo([fine, broken], "the control: both are stored once the role exists");
    }

    [Fact]
    public async Task A_document_with_one_good_screen_and_one_bad_one_plans_with_the_error_and_applies_neither()
    {
        var w = await _kit.WorldAsync();
        var (good, bad) = (NewSlug(), NewSlug());
        var document = new
        {
            version = 1,
            screens = new Dictionary<string, object>
            {
                [good] = Standard(w),
                [bad] = Body(w.Type.Name, ["Title", "Nope"], [w.Clerk.Name]),
            },
        };

        var (planned, plan) = await PlanAsync(w.Admin, document);
        var (applied, body) = await ApplyAsync(w.Admin, document);
        var stored = await _kit.StoredAsync(w.Tenant);
        var rows = await _kit.AuditAsync(w.Tenant);
        var (fixedApply, fixedBody) = await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [good] = Standard(w), [bad] = Standard(w) } });

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Errors(plan).Should().Equal([$"'{bad}': fields: 'Nope' is not a field of the content type '{w.Type.Name}'."]);
        Changes(plan).Should().Equal([$"screens/{good} create"], "the good screen is planned, and the bad one is not");
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        Errors(body).Should().Equal(Errors(plan));
        stored.Should().BeEmpty("the good screen is not written when another fails");
        rows.Should().BeEmpty();
        fixedApply.StatusCode.Should().Be(HttpStatusCode.OK, fixedBody.ToString());
        (await _kit.StoredAsync(w.Tenant)).Should().HaveCount(2, "the control: with the bad screen put right, both are written");
    }

    [Fact]
    public async Task A_screen_may_name_a_role_a_content_type_and_a_workflow_the_same_document_creates()
    {
        var tenant = await _kit.Screens.TenantAsync();
        var admin = await _kit.Callers.SuperAdminAsync(tenant);
        var (type, role, workflow, slug) = (TestNames.Compact("visit"), TestNames.Compact("Desk "), TestNames.Compact("notify-"), NewSlug());
        Dictionary<string, object> Document(bool withWorkflow)
        {
            var document = new Dictionary<string, object>
            {
                ["version"] = 1,
                ["contentTypes"] = new Dictionary<string, object> { [type] = TypeDoc("Visit", "Title", "Notes") },
                ["roles"] = new Dictionary<string, object> { [role] = RoleDoc("desk") },
                ["permissionRules"] = new Dictionary<string, object> { [$"{role}/{type}"] = RuleDoc(false) },
                ["screens"] = new Dictionary<string, object>
                {
                    [slug] = Body(type, ["Title"], [role], actions: [ScreenKit.Action("run", "workflow", workflow)]),
                },
            };
            if (withWorkflow)
            {
                document["workflows"] = new Dictionary<string, object> { [workflow] = WorkflowDoc(type, "https://hooks.example.com/one") };
            }

            return document;
        }

        var (_, without) = await PlanAsync(admin, Document(withWorkflow: false));
        var (applied, body) = await ApplyAsync(admin, Document(withWorkflow: true));

        Errors(without).Should().ContainSingle().Which.Should().Contain(workflow, "the control: the workflow is the one thing the screen needs from the document");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = (await _kit.StoredAsync(tenant)).Single();
        var storedRole = await _kit.Callers.InTenantAsync(tenant, s => s.Query<Role>().SingleAsync(r => r.Name == role, Ct));
        stored.RoleIds.Should().Equal(storedRole!.Id.ToString());
        stored.Actions.Single().Target.Should().Be(workflow);
    }

    // ----- limits -----

    [Fact]
    public async Task A_document_with_101_screens_is_refused_before_any_is_checked_and_100_apply()
    {
        var w = await _kit.WorldAsync();
        Dictionary<string, object> Many(int count, string type) =>
            Enumerable.Range(0, count).ToDictionary(i => $"bulk-{i:000}", _ => (object)Body(type, ["Title"], [w.Clerk.Name]));

        var (_, over) = await PlanAsync(w.Admin, new { version = 1, screens = Many(101, "no-such-type") });
        var (refused, refusedBody) = await ApplyAsync(w.Admin, new { version = 1, screens = Many(101, w.Type.Name) });
        var (accepted, body) = await ApplyAsync(w.Admin, new { version = 1, screens = Many(100, w.Type.Name) });

        Errors(over).Should().Equal(["'screens' holds 101 screens, and a tenant holds at most 100."], "a check of each would have said 'no-such-type' 101 times");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, refusedBody.ToString());
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await _kit.StoredAsync(w.Tenant)).Should().HaveCount(100);
    }

    // ----- destructive changes -----

    [Fact]
    public async Task A_stored_screen_the_document_leaves_out_is_a_destructive_change_and_a_kept_one_is_not_listed()
    {
        var w = await _kit.WorldAsync();
        var (keep, drop) = (NewSlug(), NewSlug());
        await SaveByRouteAsync(w, keep, Standard(w));
        await SaveByRouteAsync(w, drop, Standard(w));

        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [keep] = Standard(w) } });

        Changes(plan).Should().Equal([$"screens/{drop} destructive"]);
        plan.GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue();
        plan.GetProperty("sections")[0].GetProperty("changes")[0].GetProperty("summary").GetString().Should().Be($"delete screen '{drop}'");
    }

    [Fact]
    public async Task Apply_without_allowDestructive_is_409_and_keeps_the_screen()
    {
        var w = await _kit.WorldAsync();
        var (keep, drop) = (NewSlug(), NewSlug());
        await SaveByRouteAsync(w, keep, Standard(w));
        await SaveByRouteAsync(w, drop, Standard(w));
        var before = (await _kit.AuditAsync(w.Tenant)).Count;

        var (response, body) = await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [keep] = Standard(w) } });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeFalse();
        (await _kit.StoredAsync(w.Tenant)).Select(s => s.Slug).Should().BeEquivalentTo([keep, drop]);
        (await _kit.AuditAsync(w.Tenant)).Should().HaveCount(before, "the refused apply wrote no screen row");
    }

    [Fact]
    public async Task With_allowDestructive_the_screen_is_removed_and_the_removal_is_audited()
    {
        var w = await _kit.WorldAsync();
        var (keep, drop) = (NewSlug(), NewSlug());
        await SaveByRouteAsync(w, keep, Standard(w));
        await SaveByRouteAsync(w, drop, Standard(w));
        var dropped = (await _kit.StoredAsync(w.Tenant)).Single(s => s.Slug == drop);

        var (response, body) = await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [keep] = Standard(w) } }, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await _kit.StoredAsync(w.Tenant)).Select(s => s.Slug).Should().Equal(keep);
        var deleted = (await _kit.AuditAsync(w.Tenant)).Where(e => e.Action == "screen.deleted").ToList();
        deleted.Should().ContainSingle();
        deleted[0].TargetId.Should().Be(dropped.Id.ToString());
        deleted[0].Metadata!["slug"].ToString().Should().Be(drop);
    }

    [Fact]
    public async Task A_change_to_a_screen_is_never_destructive_whatever_it_takes_away()
    {
        var w = await _kit.WorldAsync();
        var second = await _kit.Screens.RoleAsync(w.Tenant, [ScreenKit.Reads(w.Type.Name)]);
        var slug = NewSlug();
        await SaveByRouteAsync(w, slug, Standard(w, roles: [w.Clerk.Name, second.Name]));
        var narrower = Body(w.Type.Name, ["Title"], [w.Clerk.Name], title: "Narrower");

        var (response, body) = await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [slug] = narrower } });

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Changes(body).Should().Equal([$"screens/{slug} change"]);
        body.GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse();
        var details = body.GetProperty("sections")[0].GetProperty("changes")[0].GetProperty("details").EnumerateArray().Select(d => d.GetString()).ToList();
        details.Should().BeEquivalentTo("title changes", "fields changes", "roles changes");
        var stored = (await _kit.StoredAsync(w.Tenant)).Single();
        (stored.Title, stored.Fields.Count, stored.RoleIds.Count).Should().Be(("Narrower", 1, 1));
    }

    // ----- what a plan writes, and what an apply writes -----

    [Fact]
    public async Task A_plan_lists_a_change_a_removal_and_a_creation()
    {
        var w = await _kit.WorldAsync();
        var (changed, removed, added) = (NewSlug(), NewSlug(), NewSlug());
        await SaveByRouteAsync(w, changed, Standard(w, "Before"));
        await SaveByRouteAsync(w, removed, Standard(w));
        var document = new
        {
            version = 1,
            screens = new Dictionary<string, object> { [changed] = Standard(w, "After"), [added] = Standard(w) },
        };

        var (_, plan) = await PlanAsync(w.Admin, document);

        Changes(plan).Should().BeEquivalentTo([$"screens/{changed} change", $"screens/{removed} destructive", $"screens/{added} create"]);
    }

    [Fact]
    public async Task A_plan_of_a_document_an_apply_would_commit_writes_no_screen_and_no_screen_audit_row()
    {
        var w = await _kit.WorldAsync();
        var (changed, kept, added) = (NewSlug(), NewSlug(), NewSlug());
        await SaveByRouteAsync(w, changed, Standard(w, "Before"));
        await SaveByRouteAsync(w, kept, Standard(w));
        var before = await _kit.StoredAsync(w.Tenant);
        var rows = (await _kit.AuditAsync(w.Tenant)).Count;
        var document = new
        {
            version = 1,
            screens = new Dictionary<string, object> { [changed] = Standard(w, "After"), [kept] = Standard(w), [added] = Standard(w) },
        };

        var (planned, plan) = await PlanAsync(w.Admin, document);
        var plannedWrites = (await _kit.StoredAsync(w.Tenant), (await _kit.AuditAsync(w.Tenant)).Count);
        var (applied, body) = await ApplyAsync(w.Admin, document);

        // Nothing but being a plan keeps this document from being written: no removal, no error, no refusal.
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Changes(plan).Should().BeEquivalentTo([$"screens/{changed} change", $"screens/{added} create"]);
        plan.GetProperty("hasDestructiveChanges").GetBoolean().Should().BeFalse();
        Errors(plan).Should().BeEmpty();
        Lines(plan, "refusals").Should().BeEmpty();
        plannedWrites.Item1.Select(s => (s.Slug, s.Title, s.UpdatedAt)).Should().Equal(before.Select(s => (s.Slug, s.Title, s.UpdatedAt)));
        plannedWrites.Item1.Should().HaveCount(before.Count);
        plannedWrites.Item2.Should().Be(rows);
        // The control: the same document, applied, is written, so the plan above was the only thing holding it back.
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = await _kit.StoredAsync(w.Tenant);
        stored.Should().HaveCount(3);
        stored.Single(s => s.Slug == changed).Title.Should().Be("After");
        (await _kit.AuditAsync(w.Tenant)).Should().HaveCount(rows + 2);
    }

    [Fact]
    public async Task Apply_stores_what_the_route_stores_for_the_same_body()
    {
        var w = await _kit.WorldAsync();
        var flow = await _kit.Screens.TypeAsync(w.Tenant);
        flow.Lifecycle = new LifecycleDefinition
        {
            States = ["Draft", "Approved"], InitialState = "Draft",
            Transitions = [new StateTransition { Name = "Approve", From = "Draft", To = "Approved" }],
        };
        await _kit.Callers.StoreInTenantAsync(w.Tenant, flow);
        var reads = await _kit.Screens.RoleAsync(w.Tenant, [ScreenKit.Reads(flow.Name)]);
        var body = Body(flow.Name.ToUpperInvariant(), [], [reads.Name, reads.Id.ToString(), reads.Name], kind: "form", order: 3, title: "  Padded  ");
        body["fields"] = new object[] { new { name = "title", label = "  Heading  " }, new { name = "NOTES" } };
        body["actions"] = new[] { ScreenKit.Action("go", "transition", "approve") };
        var (viaRoute, viaApply) = (NewSlug(), NewSlug());

        await SaveByRouteAsync(w, viaRoute, body);
        var (response, applied) = await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object> { [viaRoute] = body, [viaApply] = body } });

        response.StatusCode.Should().Be(HttpStatusCode.OK, applied.ToString());
        var stored = await _kit.StoredAsync(w.Tenant);
        var (a, b) = (stored.Single(s => s.Slug == viaRoute), stored.Single(s => s.Slug == viaApply));
        Changes(applied).Should().Equal([$"screens/{viaApply} create"], "the screen the route saved is already what the document says");
        string Shape(ScreenDefinition s) => JsonSerializer.Serialize(new { s.Title, s.Kind, s.ContentType, s.Fields, s.Actions, s.RoleIds, s.Order, s.UpdatedBy });
        Shape(b).Should().Be(Shape(a));
        b.Title.Should().Be("Padded");
        b.ContentType.Should().Be(flow.Name);
        b.Fields.Select(f => (f.Name, f.Label)).Should().Equal(("Title", "Heading"), ("Notes", (string?)null));
        b.Actions.Single().Target.Should().Be("Approve");
        b.RoleIds.Should().Equal(reads.Id.ToString());
        b.UpdatedBy.Should().NotBeNull().And.NotBe(Guid.Empty);
        b.CreatedAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
        b.UpdatedAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task Apply_writes_screen_created_updated_and_deleted_rows_naming_the_slug_the_type_and_the_roles()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        Dictionary<string, object> Screens(string title) => new() { [slug] = Standard(w, title) };

        (await ApplyAsync(w.Admin, new { version = 1, screens = Screens("One") })).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApplyAsync(w.Admin, new { version = 1, screens = Screens("Two") })).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApplyAsync(w.Admin, new { version = 1, screens = new Dictionary<string, object>() }, allowDestructive: true)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await _kit.AuditAsync(w.Tenant);
        rows.Select(r => r.Action).Should().Equal("screen.created", "screen.updated", "screen.deleted");
        rows.Select(r => r.TargetId).Distinct().Should().ContainSingle();
        rows.Should().OnlyContain(r => r.TargetType == nameof(ScreenDefinition) && r.ActorUserId != null);
        rows[0].Metadata!["slug"].ToString().Should().Be(slug);
        rows[0].Metadata!["kind"].ToString().Should().Be("list");
        rows[0].Metadata!["contentType"].ToString().Should().Be(w.Type.Name);
        rows[0].Metadata!["roles"].ToString().Should().Be("1");
        (await _kit.AuditAsync(w.Tenant, "config.applied")).Should().HaveCount(3);
    }

    // ----- capability -----

    [Fact]
    public async Task A_caller_with_manage_config_and_without_manage_screens_gets_403_and_export_withholds_the_section()
    {
        var w = await _kit.WorldAsync();
        var slug = NewSlug();
        await SaveByRouteAsync(w, slug, Standard(w));
        var restricted = await _kit.Callers.ClientAsync(w.Tenant, [await _kit.Callers.RoleAsync(SystemCapabilities.ManageConfig)]);
        var holder = await _kit.Callers.ClientAsync(w.Tenant, [await _kit.Callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.ManageScreens)]);
        var document = new { version = 1, screens = new Dictionary<string, object> { [slug] = Standard(w, "Changed") } };
        var screensOnly = await _kit.Callers.ClientAsync(w.Tenant, [await _kit.Callers.RoleAsync(SystemCapabilities.ManageScreens)]);

        var (exportedWithoutConfig, _) = await ExportAsync(screensOnly);
        var (planWithoutConfig, _) = await PlanAsync(screensOnly, document);
        var (applyWithoutConfig, _) = await ApplyAsync(screensOnly, document);
        var (_, withheld) = await ExportAsync(restricted);
        var (planned, plannedBody) = await PlanAsync(restricted, document);
        var (applied, appliedBody) = await ApplyAsync(restricted, document);
        var (_, empty) = await PlanAsync(restricted, new { version = 1 });
        var (_, control) = await ExportAsync(holder);
        var (controlPlan, controlBody) = await PlanAsync(holder, document);

        withheld.GetProperty("withheld").EnumerateArray().Select(s => s.GetString()).Should().Contain("screens");
        Names(withheld).Should().Contain("version").And.NotContain("screens");
        planned.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        applied.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        new[] { exportedWithoutConfig, planWithoutConfig, applyWithoutConfig }.Select(r => r.StatusCode).Should()
            .OnlyContain(c => c == HttpStatusCode.Forbidden, "the config routes still need manage_config, so manage_screens alone reaches nothing");
        plannedBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().ContainSingle()
            .Which.Should().Contain("'screens' section needs the 'manage_screens' capability");
        appliedBody.GetProperty("applied").GetBoolean().Should().BeFalse();
        (await _kit.StoredAsync(w.Tenant)).Single().Title.Should().Be("A screen", "the refused apply wrote nothing");
        empty.GetProperty("isEmpty").GetBoolean().Should().BeTrue("a document that does not name the section is not held to its capability");
        control.GetProperty("withheld").EnumerateArray().Select(s => s.GetString()).Should().NotContain("screens");
        Names(control.GetProperty("screens")).Should().Equal(slug);
        controlPlan.StatusCode.Should().Be(HttpStatusCode.OK, controlBody.ToString());
        Changes(controlBody).Should().Equal([$"screens/{slug} change"]);
    }

    // ----- tenancy and visibility -----

    [Fact]
    public async Task Screens_of_one_tenant_are_never_read_or_changed_by_an_apply_in_another()
    {
        var acme = await _kit.WorldAsync();
        var globex = await _kit.WorldAsync();
        await SaveByRouteAsync(acme, "till", Standard(acme, "Acme till"));
        await SaveByRouteAsync(globex, "till", Standard(globex, "Globex till"));

        var (changed, changedBody) = await ApplyAsync(globex.Admin, new { version = 1, screens = new Dictionary<string, object> { ["till"] = Standard(globex, "Globex renamed") } });
        var (_, export) = await ExportAsync(acme.Admin, "screens");
        var (removed, removedBody) = await ApplyAsync(globex.Admin, new { version = 1, screens = new Dictionary<string, object>() }, allowDestructive: true);

        changed.StatusCode.Should().Be(HttpStatusCode.OK, changedBody.ToString());
        removed.StatusCode.Should().Be(HttpStatusCode.OK, removedBody.ToString());
        export.GetProperty("screens").GetProperty("till").GetProperty("title").GetString().Should().Be("Acme till");
        (await _kit.StoredAsync(acme.Tenant)).Single().Title.Should().Be("Acme till", "an apply in another tenant changed and then removed its own 'till'");
        (await _kit.StoredAsync(globex.Tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_screens_list_shows_an_applied_change_at_once_and_an_apply_sees_a_route_change_at_once()
    {
        var w = await _kit.WorldAsync();
        var member = await _kit.Screens.ClientAsync(w.Tenant, w.Clerk);
        var slug = NewSlug();
        Dictionary<string, object> Screens(string title) => new() { [slug] = Standard(w, title) };
        async Task<List<(string Slug, string Title)>> SeenAsync()
        {
            var page = await ScreenKit.BodyAsync(await member.GetAsync("/api/screens", Ct));
            return [.. page.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("slug").GetString()!, i.GetProperty("title").GetString()!))];
        }

        var empty = await SeenAsync();
        await ApplyAsync(w.Admin, new { version = 1, screens = Screens("First") });
        var created = await SeenAsync();
        await ApplyAsync(w.Admin, new { version = 1, screens = Screens("Second") });
        var updated = await SeenAsync();
        var all = await ScreenKit.BodyAsync(await w.Admin.GetAsync("/api/screens?all=true", Ct));
        var put = await ScreenKit.ReplaceAsync(w.Admin, slug, ForRoute(slug, Standard(w, "Third")));
        var (_, exported) = await ExportAsync(w.Admin, "screens");
        (await w.Admin.DeleteAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var (_, replan) = await PlanAsync(w.Admin, new { version = 1, screens = Screens("Third") });

        empty.Should().BeEmpty();
        created.Should().Equal([(slug, "First")]);
        updated.Should().Equal([(slug, "Second")]);
        all.GetProperty("items")[0].GetProperty("roles").EnumerateArray().Select(r => r.GetString()).Should().Equal(w.Clerk.Name);
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        exported.GetProperty("screens").GetProperty(slug).GetProperty("title").GetString().Should().Be("Third");
        Changes(replan).Should().Equal([$"screens/{slug} create"]);
    }

    [Fact]
    public async Task A_screen_an_apply_stores_is_a_row_of_its_tenant_for_the_tenant_walkers_and_no_other()
    {
        var acme = await _kit.WorldAsync();
        var globex = await _kit.WorldAsync();
        await ApplyAsync(acme.Admin, new { version = 1, screens = new Dictionary<string, object> { [NewSlug()] = Standard(acme) } });

        async Task<long> RowsAsync(string tenant)
        {
            await using var connection = fixture.Services.GetRequiredService<IDocumentStore>().Storage.Database.CreateConnection();
            await connection.OpenAsync(Ct);
            await using var count = connection.CreateCommand();
            count.CommandText = "select count(*) from mt_doc_screens where tenant_id = @tenant";
            count.Parameters.AddWithValue("tenant", tenant);
            return (long)(await count.ExecuteScalarAsync(Ct))!;
        }

        (await RowsAsync(acme.Tenant)).Should().Be(1);
        (await RowsAsync(globex.Tenant)).Should().Be(0);
    }
}
