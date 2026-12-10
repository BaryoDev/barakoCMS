using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>A caller sees the screens their own roles are listed on, and a hidden screen is as good as missing.</summary>
[Collection("Integration1")]
public class ScreenVisibilityTests(IntegrationTestFixture fixture)
{
    private readonly ScreenKit _kit = new(fixture);

    private sealed record Setup(string Tenant, ContentTypeDefinition Type, Role Clerk, Role Other, HttpClient Manager);

    private async Task<Setup> SeedAsync()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var clerk = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var other = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        return new Setup(tenant, type, clerk, other, await _kit.ManagerAsync(tenant));
    }

    private static async Task<JsonElement> SavedAsync(HttpClient manager, object screen)
    {
        var response = await SaveAsync(manager, screen);
        var body = await BodyAsync(response);
        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        return body;
    }

    [Fact]
    public async Task The_list_holds_the_screens_the_callers_role_is_listed_on_and_not_the_others()
    {
        var s = await SeedAsync();
        var mine = Slug("mine");
        var theirs = Slug("theirs");
        await SavedAsync(s.Manager, Screen(mine, s.Type.Name, ["Title"], [s.Clerk.Name]));
        await SavedAsync(s.Manager, Screen(theirs, s.Type.Name, ["Title"], [s.Other.Name]));

        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);
        var response = await clerk.GetAsync("/api/screens", Ct);
        var page = await BodyAsync(response);

        response.StatusCode.Should().Be(HttpStatusCode.OK, page.ToString());
        Slugs(page).Should().NotBeEmpty("the hidden screen is only absent against a list that shows something");
        Slugs(page).Should().Equal(mine);
        page.ToString().Should().NotContain(theirs);
    }

    [Fact]
    public async Task A_caller_with_no_role_on_any_screen_gets_an_empty_list_and_a_404_on_each_slug()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var outsider = await _kit.ClientAsync(s.Tenant, await _kit.RoleAsync(s.Tenant));

        var page = await BodyAsync(await outsider.GetAsync("/api/screens", Ct));
        var one = await outsider.GetAsync($"/api/screens/{slug}", Ct);

        page.GetProperty("items").GetArrayLength().Should().Be(0);
        page.GetProperty("totalItems").GetInt32().Should().Be(0);
        one.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_hidden_screen_answers_the_same_404_as_a_slug_that_is_not_there()
    {
        var s = await SeedAsync();
        var hidden = Slug("hidden");
        var visible = Slug("visible");
        await SavedAsync(s.Manager, Screen(hidden, s.Type.Name, ["Title"], [s.Other.Name]));
        await SavedAsync(s.Manager, Screen(visible, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var control = await clerk.GetAsync($"/api/screens/{visible}", Ct);
        var refused = await clerk.GetAsync($"/api/screens/{hidden}", Ct);
        var missing = await clerk.GetAsync($"/api/screens/{Slug("missing")}", Ct);

        control.StatusCode.Should().Be(HttpStatusCode.OK, "the caller does see a screen their role is on");
        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Be(await missing.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_screen_body_for_a_person_who_does_not_manage_screens_never_carries_the_roles()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var list = await (await clerk.GetAsync("/api/screens", Ct)).Content.ReadAsStringAsync(Ct);
        var one = await (await clerk.GetAsync($"/api/screens/{slug}", Ct)).Content.ReadAsStringAsync(Ct);

        list.Should().Contain(slug);
        one.Should().Contain(slug);
        foreach (var body in new[] { list, one })
        {
            body.Should().NotContainEquivalentOf("roleIds");
            body.Should().NotContainEquivalentOf("\"roles\"");
            body.Should().NotContain(s.Clerk.Name);
            body.Should().NotContain(s.Clerk.Id.ToString());
        }
    }

    [Fact]
    public async Task The_all_flag_needs_manage_screens_and_then_lists_every_screen_with_its_role_names()
    {
        var s = await SeedAsync();
        var first = Slug("first");
        var second = Slug("second");
        await SavedAsync(s.Manager, Screen(first, s.Type.Name, ["Title"], [s.Clerk.Name]));
        await SavedAsync(s.Manager, Screen(second, s.Type.Name, ["Title"], [s.Other.Name, s.Clerk.Id.ToString()]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var refused = await clerk.GetAsync("/api/screens?all=true", Ct);
        var everything = await BodyAsync(await s.Manager.GetAsync("/api/screens?all=true", Ct));

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().NotContain(first, "a refusal says nothing about the screens");
        Slugs(everything).Should().BeEquivalentTo([first, second]);
        var roles = everything.GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("slug").GetString()!, i => i.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).ToList());
        roles[first].Should().Equal(s.Clerk.Name);
        roles[second].Should().Equal([s.Other.Name, s.Clerk.Name], "a role given by id is answered by name");
    }

    [Fact]
    public async Task A_manager_is_not_shown_a_screen_only_because_they_manage_screens()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));

        var list = await BodyAsync(await s.Manager.GetAsync("/api/screens", Ct));
        var one = await s.Manager.GetAsync($"/api/screens/{slug}", Ct);

        list.GetProperty("items").GetArrayLength().Should().Be(0, "visibility is by role, and manage_screens is not a role on the screen");
        one.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Order_runs_from_zero_among_the_screens_the_caller_sees_so_a_gap_does_not_show_a_hidden_one()
    {
        var s = await SeedAsync();
        var a = Slug("a");
        var gap = Slug("gap");
        var b = Slug("b");
        await SavedAsync(s.Manager, Screen(b, s.Type.Name, ["Title"], [s.Clerk.Name], order: 9));
        await SavedAsync(s.Manager, Screen(gap, s.Type.Name, ["Title"], [s.Other.Name], order: 7));
        await SavedAsync(s.Manager, Screen(a, s.Type.Name, ["Title"], [s.Clerk.Name], order: 5));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var page = await BodyAsync(await clerk.GetAsync("/api/screens", Ct));
        var second = await BodyAsync(await clerk.GetAsync($"/api/screens/{b}", Ct));

        Slugs(page).Should().Equal(a, b);
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("order").GetInt32()).Should().Equal(0, 1);
        second.GetProperty("order").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_stored_screen_has_the_properties_a_module_screen_has_so_one_renderer_draws_both()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title", "Notes"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var item = (await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).GetProperty("items")[0];

        static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];
        var module = typeof(barakoCMS.Features.Modules.List.ModuleScreenSummary).GetConstructors().Single()
            .GetParameters().Select(p => Camel(p.Name!)).ToList();
        module.Should().NotBeEmpty();
        item.EnumerateObject().Select(p => p.Name).Should().Equal(module);
        item.GetProperty("route").ValueKind.Should().Be(JsonValueKind.Null);
        item.GetProperty("fields")[0].EnumerateObject().Select(p => p.Name).Should().Equal("name", "type", "label", "options");
        item.GetProperty("fields")[0].GetProperty("type").GetString().Should().Be("string", "the type is read from the content type");
    }

    [Fact]
    public async Task A_stored_screen_answers_links_parameters_stats_and_field_options_as_empty_lists_never_null()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title", "Notes"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);

        var item = (await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).GetProperty("items")[0];

        item.GetProperty("links").ValueKind.Should().Be(JsonValueKind.Array);
        item.GetProperty("links").GetArrayLength().Should().Be(0);
        item.GetProperty("parameters").ValueKind.Should().Be(JsonValueKind.Array);
        item.GetProperty("parameters").GetArrayLength().Should().Be(0);
        item.GetProperty("stats").ValueKind.Should().Be(JsonValueKind.Array);
        item.GetProperty("stats").GetArrayLength().Should().Be(0);
        var fields = item.GetProperty("fields").EnumerateArray().ToArray();
        fields.Should().NotBeEmpty();
        foreach (var field in fields)
        {
            field.GetProperty("options").ValueKind.Should().Be(JsonValueKind.Array);
            field.GetProperty("options").GetArrayLength().Should().Be(0);
        }
    }

    [Fact]
    public async Task A_role_renamed_after_the_save_still_sees_the_screen_and_the_manager_sees_the_new_name()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);
        (await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).GetProperty("items").GetArrayLength().Should().Be(1);

        var renamed = $"{s.Clerk.Name}-renamed";
        await using (var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var role = await session.LoadAsync<Role>(s.Clerk.Id, Ct);
            role!.Name = renamed;
            session.Store(role);
            await session.SaveChangesAsync(Ct);
        }

        Slugs(await BodyAsync(await clerk.GetAsync("/api/screens", Ct))).Should().Equal(slug);
        var everything = await BodyAsync(await s.Manager.GetAsync("/api/screens?all=true", Ct));
        everything.GetProperty("items")[0].GetProperty("roles")[0].GetString().Should().Be(renamed);

        var stored = await _kit.ReadAsync(s.Tenant, q => q.Query<ScreenDefinition>().SingleAsync(x => x.Slug == slug, Ct));
        stored!.RoleIds.Should().Equal([s.Clerk.Id.ToString()], "the role is kept by id and never by its name");
    }

    [Fact]
    public async Task A_screen_whose_only_role_was_deleted_is_invisible_and_not_open_to_everybody()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);
        (await clerk.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the control, before the delete");

        await using (var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var role = await session.LoadAsync<Role>(s.Clerk.Id, Ct);
            role!.DeletedAt = DateTime.UtcNow;
            session.Store(role);
            await session.SaveChangesAsync(Ct);
        }

        (await clerk.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var everyone = await _kit.ClientAsync(s.Tenant, s.Other);
        Slugs(await BodyAsync(await everyone.GetAsync("/api/screens", Ct))).Should().BeEmpty();
        Slugs(await BodyAsync(await s.Manager.GetAsync("/api/screens?all=true", Ct))).Should().Equal(slug);
    }

    [Fact]
    public async Task A_delete_removes_the_screen_for_good()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);
        (await clerk.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var deleted = await s.Manager.DeleteAsync($"/api/screens/{slug}", Ct);
        var again = await s.Manager.DeleteAsync($"/api/screens/{slug}", Ct);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await clerk.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _kit.ReadAsync(s.Tenant, q => q.Query<ScreenDefinition>().CountAsync(Ct))).Should().Be(0, "a hard delete leaves no row behind");
        var recreated = await SaveAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name]));
        recreated.StatusCode.Should().Be(HttpStatusCode.OK, "the slug is free again");
    }

    [Fact]
    public async Task An_update_replaces_the_screen_keeps_the_slug_and_answers_for_a_missing_one_with_404()
    {
        var s = await SeedAsync();
        var slug = Slug();
        await SavedAsync(s.Manager, Screen(slug, s.Type.Name, ["Title"], [s.Clerk.Name], title: "Before"));

        var updated = await ReplaceAsync(s.Manager, slug, Screen(slug, s.Type.Name, ["Title", "Notes"], [s.Other.Name], title: "After", order: 3));
        var body = await BodyAsync(updated);
        var missing = await ReplaceAsync(s.Manager, Slug("none"), Screen(Slug("none"), s.Type.Name, ["Title"], [s.Clerk.Name]));

        updated.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("title").GetString().Should().Be("After");
        body.GetProperty("order").GetInt32().Should().Be(3);
        body.GetProperty("fields").GetArrayLength().Should().Be(2);
        body.GetProperty("roles")[0].GetString().Should().Be(s.Other.Name);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var clerk = await _kit.ClientAsync(s.Tenant, s.Clerk);
        (await clerk.GetAsync($"/api/screens/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the screen moved to the other role");
    }
}
