using System.Net;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Models;
using static BarakoCMS.Tests.Features.Screens.ScreenKit;

namespace BarakoCMS.Tests.Features.Screens;

/// <summary>
/// A save refuses a field one of the screen's roles cannot read, and an action that names a
/// transition or workflow that is not there. Each refusal has the same save, with the thing that
/// was wrong put right, as its control.
/// </summary>
[Collection("Integration1")]
public class ScreenSaveRulesTests(IntegrationTestFixture fixture)
{
    private readonly ScreenKit _kit = new(fixture);

    private async Task<(HttpResponseMessage Response, string Text)> TrySaveAsync(HttpClient manager, object screen)
    {
        var response = await SaveAsync(manager, screen);
        return (response, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_sensitive_field_is_refused_for_a_role_without_view_sensitive_and_saves_for_one_with_it()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant, Field("Salary", SensitivityLevel.Sensitive));
        var plain = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var trusted = await _kit.RoleAsync(tenant, [Reads(type.Name)], SystemCapabilities.ViewSensitive);
        var manager = await _kit.ManagerAsync(tenant);

        var refused = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title", "Salary"], [plain.Name]));
        var control = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title", "Salary"], [trusted.Name]));

        refused.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain("Salary").And.Contain(plain.Name);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    [Fact]
    public async Task A_field_that_lists_other_roles_is_refused_for_a_role_it_leaves_out()
    {
        var tenant = await _kit.TenantAsync();
        var listed = await _kit.RoleAsync(tenant);
        var type = await _kit.TypeAsync(tenant, Field("Salary", SensitivityLevel.Sensitive, listed.Id.ToString()));
        var left = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        await SetPermissionsAsync(listed, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var refused = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title", "Salary"], [left.Name]));
        var control = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title", "Salary"], [listed.Name]));

        refused.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain("Salary").And.Contain(left.Name);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    private async Task SetPermissionsAsync(Role role, List<ContentTypePermission> permissions)
    {
        await using var session = fixture.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        var stored = await session.LoadAsync<Role>(role.Id, Ct);
        stored!.Permissions = permissions;
        session.Store(stored);
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_field_the_read_rule_leaves_out_of_its_readable_fields_is_refused()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var narrow = await _kit.RoleAsync(tenant, [Reads(type.Name, "Title")]);
        var manager = await _kit.ManagerAsync(tenant);

        var refused = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title", "Notes"], [narrow.Name]));
        var control = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title"], [narrow.Name]));

        refused.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain("Notes").And.Contain(narrow.Name);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    [Fact]
    public async Task A_role_with_no_read_rule_on_the_type_reads_nothing_so_it_is_refused()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var none = await _kit.RoleAsync(tenant);
        var disabled = await _kit.RoleAsync(tenant, [new ContentTypePermission { ContentTypeSlug = type.Name }]);
        var reads = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var absent = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title"], [none.Name]));
        var off = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title"], [disabled.Name]));
        var control = await TrySaveAsync(manager, Screen(Slug("c"), type.Name, ["Title"], [reads.Name]));

        absent.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, absent.Text);
        absent.Text.Should().Contain(none.Name).And.Contain("Read rule");
        off.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, off.Text);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    [Fact]
    public async Task One_role_of_two_that_cannot_read_a_field_refuses_the_whole_screen()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var wide = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var narrow = await _kit.RoleAsync(tenant, [Reads(type.Name, "Title")]);
        var manager = await _kit.ManagerAsync(tenant);

        var refused = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title", "Notes"], [wide.Name, narrow.Name]));
        var control = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title", "Notes"], [wide.Name]));

        refused.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        refused.Text.Should().Contain(narrow.Name).And.NotContain(wide.Name);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    [Fact]
    public async Task A_field_or_content_type_that_does_not_exist_is_refused_by_name()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var field = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title", "Nope"], [role.Name]));
        var missingType = await TrySaveAsync(manager, Screen(Slug("b"), "no-such-type", ["Title"], [role.Name]));
        var spelled = await TrySaveAsync(manager, Screen(Slug("c"), type.Name.ToUpperInvariant(), ["title"], [role.Name]));

        field.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, field.Text);
        field.Text.Should().Contain("Nope");
        missingType.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, missingType.Text);
        missingType.Text.Should().Contain("no-such-type");
        spelled.Response.StatusCode.Should().Be(HttpStatusCode.OK, "a type and a field are matched ignoring case, and stored as the type spells them: " + spelled.Text);
    }

    [Fact]
    public async Task A_role_that_does_not_exist_in_the_tenant_is_refused_and_a_screen_needs_a_role()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var manager = await _kit.ManagerAsync(tenant);

        var unknown = await TrySaveAsync(manager, Screen(Slug("a"), type.Name, ["Title"], ["No such role"]));
        var none = await TrySaveAsync(manager, Screen(Slug("b"), type.Name, ["Title"], []));

        unknown.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, unknown.Text);
        unknown.Text.Should().Contain("No such role");
        none.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, none.Text);
        none.Text.Should().Contain("at least one role");
    }

    [Fact]
    public async Task A_transition_the_type_does_not_declare_is_refused_and_one_it_declares_is_stored_as_it_spells_it()
    {
        var tenant = await _kit.TenantAsync();
        var plain = await _kit.TypeAsync(tenant);
        var flow = await _kit.TypeAsync(tenant);
        flow.Lifecycle = new LifecycleDefinition
        {
            States = ["Draft", "Approved"],
            InitialState = "Draft",
            Transitions = [new StateTransition { Name = "Approve", From = "Draft", To = "Approved" }],
        };
        await _kit.StoreAsync(tenant, flow);
        var role = await _kit.RoleAsync(tenant, [Reads(plain.Name), Reads(flow.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var noLifecycle = await TrySaveAsync(manager, Screen(Slug("a"), plain.Name, ["Title"], [role.Name], [Action("go", "transition", "Approve")]));
        var wrongName = await TrySaveAsync(manager, Screen(Slug("b"), flow.Name, ["Title"], [role.Name], [Action("go", "transition", "Reject")]));
        var slug = Slug("c");
        var control = await TrySaveAsync(manager, Screen(slug, flow.Name, ["Title"], [role.Name], [Action("go", "transition", "approve")]));

        noLifecycle.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, noLifecycle.Text);
        noLifecycle.Text.Should().Contain("Approve");
        wrongName.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, wrongName.Text);
        wrongName.Text.Should().Contain("Reject");
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
        control.Text.Should().Contain("\"target\":\"Approve\"").And.Contain("/api/contents/{id}/status");
    }

    [Fact]
    public async Task A_workflow_that_is_missing_repeated_or_aimed_at_another_type_is_refused()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var other = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var good = TestNames.Compact("good");
        var twice = TestNames.Compact("twice");
        var elsewhere = TestNames.Compact("elsewhere");
        await _kit.StoreAsync(tenant,
            Workflow(good, type.Name), Workflow(twice, type.Name), Workflow(twice, type.Name), Workflow(elsewhere, other.Name));
        var manager = await _kit.ManagerAsync(tenant);

        async Task<(HttpResponseMessage Response, string Text)> WithAsync(string name) =>
            await TrySaveAsync(manager, Screen(Slug("w"), type.Name, ["Title"], [role.Name], [Action("run", "workflow", name)]));

        var missing = await WithAsync("no-such-workflow");
        var repeated = await WithAsync(twice);
        var wrongType = await WithAsync(elsewhere);
        var control = await WithAsync(good);

        missing.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, missing.Text);
        missing.Text.Should().Contain("no-such-workflow");
        repeated.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, repeated.Text);
        repeated.Text.Should().Contain(twice).And.Contain("2 workflows");
        wrongType.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, wrongType.Text);
        wrongType.Text.Should().Contain(elsewhere);
        control.Response.StatusCode.Should().Be(HttpStatusCode.OK, control.Text);
    }

    internal static WorkflowDefinition Workflow(string name, string type) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        TriggerContentType = type,
        TriggerEvent = "Created",
    };

    [Fact]
    public async Task The_101st_screen_the_51st_field_the_11th_action_and_the_21st_role_are_each_refused_with_a_reason()
    {
        var tenant = await _kit.TenantAsync();
        var many = Enumerable.Range(0, 51).Select(i => Field($"F{i}")).ToArray();
        var type = await _kit.TypeAsync(tenant, many);
        var roles = new List<Role>();
        for (var i = 0; i < 21; i++)
        {
            roles.Add(await _kit.RoleAsync(tenant, [Reads(type.Name)]));
        }

        var manager = await _kit.ManagerAsync(tenant);
        var all = Enumerable.Range(0, 51).Select(i => $"F{i}").ToArray();

        var fields = await TrySaveAsync(manager, Screen(Slug("f"), type.Name, all, [roles[0].Name]));
        var fiftyFields = await TrySaveAsync(manager, Screen(Slug("g"), type.Name, all[..50], [roles[0].Name]));
        var actions = await TrySaveAsync(manager, Screen(
            Slug("h"), type.Name, ["F0"], [roles[0].Name],
            Enumerable.Range(0, 11).Select(i => Action($"a{i}", "workflow", "x")).ToArray()));
        var tooManyRoles = await TrySaveAsync(manager, Screen(Slug("i"), type.Name, ["F0"], roles.Select(r => r.Name).ToArray()));
        var twentyRoles = await TrySaveAsync(manager, Screen(Slug("j"), type.Name, ["F0"], roles.Take(20).Select(r => r.Name).ToArray()));

        fields.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, fields.Text);
        fields.Text.Should().Contain("at most 50 fields");
        fiftyFields.Response.StatusCode.Should().Be(HttpStatusCode.OK, fiftyFields.Text);
        actions.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, actions.Text);
        actions.Text.Should().Contain("at most 10 actions");
        tooManyRoles.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, tooManyRoles.Text);
        tooManyRoles.Text.Should().Contain("at most 20 roles");
        twentyRoles.Response.StatusCode.Should().Be(HttpStatusCode.OK, twentyRoles.Text);
    }

    [Fact]
    public async Task A_tenant_holds_at_most_100_screens()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var seeded = Enumerable.Range(0, 99).Select(i => new barakoCMS.Features.Screens.ScreenDefinition
        {
            Id = Guid.NewGuid(),
            Slug = $"seed-{i}",
            Title = "Seed",
            Kind = "list",
            ContentType = type.Name,
            Fields = [new barakoCMS.Features.Screens.ScreenField { Name = "Title" }],
            RoleIds = [role.Id.ToString()],
        }).Cast<object>().ToArray();
        await _kit.StoreAsync(tenant, seeded);

        var hundredth = await TrySaveAsync(manager, Screen(Slug("h"), type.Name, ["Title"], [role.Name]));
        var overflow = await TrySaveAsync(manager, Screen(Slug("o"), type.Name, ["Title"], [role.Name]));

        hundredth.Response.StatusCode.Should().Be(HttpStatusCode.OK, "the 100th fits: " + hundredth.Text);
        overflow.Response.StatusCode.Should().Be(HttpStatusCode.Conflict, overflow.Text);
        overflow.Text.Should().Contain("at most 100 screens");
    }

    [Fact]
    public async Task A_long_title_label_slug_or_action_target_and_a_control_or_bidi_character_are_refused()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        async Task<(HttpResponseMessage Response, string Text)> WithTitleAsync(string title) =>
            await TrySaveAsync(manager, Screen(Slug("t"), type.Name, ["Title"], [role.Name], title: title));

        var longTitle = await WithTitleAsync(new string('x', 61));
        var bidi = await WithTitleAsync("Open \u202Etxt.exe");
        var isolate = await WithTitleAsync("Open \u2066 now");
        var control = await WithTitleAsync("Line\u0007bell");
        var newline = await WithTitleAsync("two\nlines");
        var longSlug = await TrySaveAsync(manager, Screen(new string('a', 41), type.Name, ["Title"], [role.Name]));
        var upper = await TrySaveAsync(manager, Screen("Not-A-Slug", type.Name, ["Title"], [role.Name]));
        var okTitle = await WithTitleAsync(new string('x', 60));
        var okSlug = await TrySaveAsync(manager, Screen(new string('a', 40), type.Name, ["Title"], [role.Name]));
        var longTarget = await TrySaveAsync(manager, Screen(
            Slug("l"), type.Name, ["Title"], [role.Name], [Action("go", "workflow", new string('w', 121))]));

        foreach (var refused in new[] { longTitle, bidi, isolate, control, newline, longSlug, upper, longTarget })
        {
            refused.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, refused.Text);
        }

        okTitle.Response.StatusCode.Should().Be(HttpStatusCode.OK, "60 characters is the limit and fits: " + okTitle.Text);
        okSlug.Response.StatusCode.Should().Be(HttpStatusCode.OK, "40 characters is the limit and fits: " + okSlug.Text);
    }

    [Fact]
    public async Task A_title_with_a_format_character_outside_the_basic_plane_is_refused_as_one_inside_it_is()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        async Task<(HttpResponseMessage Response, string Text)> WithTitleAsync(string title) =>
            await TrySaveAsync(manager, Screen(Slug("t"), type.Name, ["Title"], [role.Name], title: title));

        var inside = await WithTitleAsync("Open \u202Etxt");
        var outside = await WithTitleAsync("Open " + char.ConvertFromUtf32(0xE0041) + "txt");
        var emoji = await WithTitleAsync("Open " + char.ConvertFromUtf32(0x1F600) + " now");

        inside.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, inside.Text);
        inside.Text.Should().Contain("no control or format characters");
        outside.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, outside.Text);
        outside.Text.Should().Contain("no control or format characters");
        emoji.Response.StatusCode.Should().Be(HttpStatusCode.OK, "an emoji is not a format character: " + emoji.Text);
    }

    [Fact]
    public async Task A_field_label_with_a_bidi_mark_and_a_repeated_field_or_action_are_refused()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var label = await TrySaveAsync(manager, new
        {
            slug = Slug("l"), title = "T", kind = "list", contentType = type.Name,
            fields = new[] { new { name = "Title", label = "Name\u200F" } }, actions = Array.Empty<object>(), roles = new[] { role.Name }, order = 0,
        });
        var repeatedField = await TrySaveAsync(manager, Screen(Slug("r"), type.Name, ["Title", "title"], [role.Name]));
        var repeatedAction = await TrySaveAsync(manager, Screen(
            Slug("s"), type.Name, ["Title"], [role.Name], [Action("go", "workflow", "x"), Action("go", "workflow", "y")]));

        label.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, label.Text);
        repeatedField.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, repeatedField.Text);
        repeatedField.Text.Should().Contain("appears twice");
        repeatedAction.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, repeatedAction.Text);
        repeatedAction.Text.Should().Contain("appears twice");
    }

    [Fact]
    public async Task Only_list_and_form_are_accepted_and_a_kind_module_screens_have_is_refused_by_name()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);

        var chart = await TrySaveAsync(manager, Screen(Slug("c"), type.Name, ["Title"], [role.Name], kind: "chart"));
        var stats = await TrySaveAsync(manager, Screen(Slug("s"), type.Name, ["Title"], [role.Name], kind: "stats"));
        var nonsense = await TrySaveAsync(manager, Screen(Slug("n"), type.Name, ["Title"], [role.Name], kind: "<script>"));
        var form = await TrySaveAsync(manager, Screen(Slug("f"), type.Name, ["Title"], [role.Name], kind: "form"));
        var list = await TrySaveAsync(manager, Screen(Slug("l"), type.Name, ["Title"], [role.Name], kind: "list"));

        chart.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, chart.Text);
        chart.Text.Should().Contain("'chart'");
        stats.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, stats.Text);
        stats.Text.Should().Contain("'stats'");
        nonsense.Response.StatusCode.Should().Be(HttpStatusCode.BadRequest, nonsense.Text);
        nonsense.Text.Should().NotContain("<script>", "a kind that is not one of ours is not echoed back");
        form.Response.StatusCode.Should().Be(HttpStatusCode.OK, form.Text);
        list.Response.StatusCode.Should().Be(HttpStatusCode.OK, list.Text);
    }

    [Fact]
    public async Task A_slug_that_is_taken_answers_409_and_an_update_runs_the_same_field_check()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var narrow = await _kit.RoleAsync(tenant, [Reads(type.Name, "Title")]);
        var manager = await _kit.ManagerAsync(tenant);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title"], [narrow.Name]))).StatusCode.Should().Be(HttpStatusCode.OK);

        var again = await SaveAsync(manager, Screen(slug, type.Name, ["Title"], [narrow.Name]));
        var widened = await ReplaceAsync(manager, slug, Screen(slug, type.Name, ["Title", "Notes"], [narrow.Name]));

        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        widened.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await widened.Content.ReadAsStringAsync(Ct)).Should().Contain("Notes");
    }

    [Fact]
    public async Task A_caller_without_manage_screens_cannot_save_replace_or_delete()
    {
        var tenant = await _kit.TenantAsync();
        var type = await _kit.TypeAsync(tenant);
        var role = await _kit.RoleAsync(tenant, [Reads(type.Name)]);
        var manager = await _kit.ManagerAsync(tenant);
        var slug = Slug();
        (await SaveAsync(manager, Screen(slug, type.Name, ["Title"], [role.Name]))).StatusCode.Should().Be(HttpStatusCode.OK, "the control");
        var clerk = await _kit.ClientAsync(tenant, role);

        var created = await SaveAsync(clerk, Screen(Slug("x"), type.Name, ["Title"], [role.Name]));
        var replaced = await ReplaceAsync(clerk, slug, Screen(slug, type.Name, ["Title"], [role.Name]));
        var deleted = await clerk.DeleteAsync($"/api/screens/{slug}", Ct);

        created.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        replaced.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        deleted.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
