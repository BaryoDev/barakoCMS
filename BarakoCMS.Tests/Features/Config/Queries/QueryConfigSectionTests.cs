using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config.Screens;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Queries.QueryConfigKit;

namespace BarakoCMS.Tests.Features.Config.Queries;

/// <summary>
/// The <c>queries</c> section of a config document (#1202): what an export writes, what a plan reports, what an apply stores,
/// that a query the document leaves out is deleted only with consent, and that a document without the section leaves them alone.
/// </summary>
[Collection("Integration1")]
public class QueryConfigSectionTests(IntegrationTestFixture fixture)
{
    private readonly QueryConfigKit _kit = new(fixture);

    private static string[] QueryLines(JsonElement plan, string kind) => ScreenConfigKit.Lines(plan, kind, "queries");

    [Fact]
    public async Task Export_leaves_out_queries_when_the_tenant_has_none_and_writes_only_the_live_ones_when_it_has_some()
    {
        var w = await _kit.WorldAsync();
        var (live, gone) = (Slug(), Slug());

        var (_, none) = await ExportAsync(w.Admin);
        await SaveOkAsync(w.Admin, live, Rows(w.Type.Name));
        await SaveOkAsync(w.Admin, gone, Totals(w.Type.Name));
        (await w.Admin.DeleteAsync($"/api/queries/{gone}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var (_, some) = await ExportAsync(w.Admin, "queries");

        Names(none).Should().Contain("version", "the export is not empty, it just has no queries").And.NotContain("queries");
        Names(some.GetProperty("queries")).Should().Equal([live], "a deleted query is not exported");
        var written = some.GetProperty("queries").GetProperty(live);
        written.GetProperty("contentType").GetString().Should().Be(w.Type.Name);
        written.TryGetProperty("slug", out _).Should().BeFalse("the key is the slug");
        written.TryGetProperty("id", out _).Should().BeFalse();
        written.TryGetProperty("text", out _).Should().BeFalse("an export writes the parts and never the text");
        (await _kit.StoredAsync(w.Tenant)).Should().HaveCount(2, "the control: the deleted query is still stored");
    }

    [Fact]
    public async Task A_document_with_parts_and_with_text_stores_what_the_save_route_stores_and_its_export_applied_back_plans_nothing()
    {
        var w = await _kit.WorldAsync();
        var (rows, totals, text, viaRoute) = (Slug("rows"), Slug("tot"), Slug("txt"), Slug("rt"));
        var textBody = new Dictionary<string, object?> { ["name"] = "As text", ["text"] = $"from {w.Type.Name} select Title, Notes limit 5" };
        var document = Document((rows, Rows(w.Type.Name)), (totals, Totals(w.Type.Name)), (text, textBody));
        await SaveOkAsync(w.Admin, viaRoute, textBody);

        var (applied, appliedBody) = await ApplyAsync(w.Admin, document);
        var (_, first) = await ExportAsync(w.Admin, "queries");
        var back = new { version = 1, queries = first.GetProperty("queries") };
        var (_, plan) = await PlanAsync(w.Admin, back);
        var (reapplied, _) = await ApplyAsync(w.Admin, back);
        var (_, second) = await ExportAsync(w.Admin, "queries");

        applied.StatusCode.Should().Be(HttpStatusCode.OK, appliedBody.ToString());
        Names(first.GetProperty("queries")).Should().BeEquivalentTo([rows, totals, text, viaRoute]);
        var asText = first.GetProperty("queries").GetProperty(text);
        var asRoute = first.GetProperty("queries").GetProperty(viaRoute);
        asText.GetProperty("limit").GetInt32().Should().Be(5, "the text says limit 5");
        asText.GetProperty("fields").EnumerateArray().Select(f => f.GetString()).Should().Equal("Title", "Notes");
        JsonElement.DeepEquals(asText, asRoute).Should().BeTrue("a document that gives text stores the query the route stores for the same text");
        Changes(plan).Should().BeEmpty("an export applied back to the tenant it came from changes nothing");
        QueryLines(plan, "errors").Should().BeEmpty();
        reapplied.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonElement.DeepEquals(first.GetProperty("queries"), second.GetProperty("queries")).Should().BeTrue("export, plan, apply and export gives equal sections");
    }

    [Fact]
    public async Task A_document_creates_a_query_and_changes_one_and_each_write_is_audited_as_the_route_audits_it()
    {
        var w = await _kit.WorldAsync();
        var (kept, fresh) = (Slug(), Slug());
        await SaveOkAsync(w.Admin, kept, Rows(w.Type.Name, "Before"));
        var document = Document((kept, Rows(w.Type.Name, "After", ["Title", "Notes"])), (fresh, Totals(w.Type.Name)));

        var (_, plan) = await PlanAsync(w.Admin, document);
        var storedByPlan = await _kit.StoredAsync(w.Tenant);
        var (applied, body) = await ApplyAsync(w.Admin, document);
        var stored = await _kit.StoredAsync(w.Tenant);

        Changes(plan).Should().Equal(new[] { $"queries/{fresh} create", $"queries/{kept} change" }.Order(StringComparer.Ordinal), "creates and changes are listed in key order");
        plan.GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("section").GetString() == "queries")
            .GetProperty("changes").EnumerateArray().Single(c => c.GetProperty("key").GetString() == kept)
            .GetProperty("details").EnumerateArray().Select(d => d.GetString()).Should().BeEquivalentTo("name changes", "fields changes");
        storedByPlan.Should().ContainSingle().Which.Name.Should().Be("Before", "a plan writes nothing");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        stored.Should().HaveCount(2);
        stored.Single(q => q.Slug == kept).Name.Should().Be("After");
        stored.Single(q => q.Slug == kept).Fields.Should().Equal("Title", "Notes");
        stored.Single(q => q.Slug == fresh).IsAggregate.Should().BeTrue();
        var audit = await _kit.AuditAsync(w.Tenant);
        audit.Should().Contain(a => a.Action == "query.created" && a.TargetId == stored.Single(q => q.Slug == fresh).Id.ToString());
        audit.Should().Contain(a => a.Action == "query.updated" && a.TargetId == stored.Single(q => q.Slug == kept).Id.ToString());
    }

    [Fact]
    public async Task A_query_the_document_leaves_out_is_marked_deleted_only_with_allowDestructive_and_a_restore_brings_it_back()
    {
        var w = await _kit.WorldAsync();
        var (kept, dropped) = (Slug(), Slug());
        await SaveOkAsync(w.Admin, kept, Rows(w.Type.Name));
        await SaveOkAsync(w.Admin, dropped, Rows(w.Type.Name, "Dropped"));
        var document = Document((kept, Rows(w.Type.Name)));

        var (_, plan) = await PlanAsync(w.Admin, document);
        var (refused, refusedBody) = await ApplyAsync(w.Admin, document);
        var keptByRefusal = await _kit.StoredAsync(w.Tenant);
        var (allowed, allowedBody) = await ApplyAsync(w.Admin, document, allowDestructive: true);
        var afterDelete = await _kit.StoredAsync(w.Tenant);
        var read = await w.Admin.GetAsync($"/api/queries/{dropped}", Ct);
        var listed = await w.Admin.GetFromJsonAsync<JsonElement>("/api/queries?deleted=true", Ct);
        var restored = await w.Admin.PostAsync($"/api/queries/{dropped}/restore", null, Ct);

        Changes(plan).Should().Equal([$"queries/{dropped} destructive"]);
        plan.GetProperty("hasDestructiveChanges").GetBoolean().Should().BeTrue("a removed query is a destructive change");
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, refusedBody.ToString());
        keptByRefusal.Should().OnlyContain(q => q.DeletedAt == null, "nothing is deleted without consent");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        afterDelete.Should().HaveCount(2, "a delete is soft: the row stays");
        afterDelete.Single(q => q.Slug == dropped).DeletedAt.Should().NotBeNull();
        afterDelete.Single(q => q.Slug == kept).DeletedAt.Should().BeNull();
        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        listed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()).Should().Equal(dropped);
        (await _kit.AuditAsync(w.Tenant)).Should().Contain(a => a.Action == "query.deleted");
        restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync(Ct));
        (await _kit.StoredAsync(w.Tenant)).Should().OnlyContain(q => q.DeletedAt == null);
    }

    [Fact]
    public async Task A_document_with_no_queries_section_leaves_every_query_alone_and_an_empty_section_removes_them_all()
    {
        var w = await _kit.WorldAsync();
        await SaveOkAsync(w.Admin, Slug(), Rows(w.Type.Name));

        var (_, without) = await PlanAsync(w.Admin, new { version = 1 });
        var (_, empty) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object>() });

        Changes(without).Should().BeEmpty("a section a document leaves out is not managed by it");
        Changes(empty).Should().ContainSingle().Which.Should().EndWith("destructive", "a section that is present means exactly these");
    }

    [Fact]
    public async Task A_key_that_names_a_deleted_query_replaces_it_as_a_save_over_a_deleted_slug_does_and_the_plan_says_so()
    {
        var w = await _kit.WorldAsync();
        var slug = Slug();
        await SaveOkAsync(w.Admin, slug, Rows(w.Type.Name, "Old"));
        (await w.Admin.DeleteAsync($"/api/queries/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var document = Document((slug, Rows(w.Type.Name, "New")));

        var (_, plan) = await PlanAsync(w.Admin, document);
        var (applied, body) = await ApplyAsync(w.Admin, document);

        Changes(plan).Should().Equal([$"queries/{slug} create"]);
        QueryLines(plan, "notes").Should().ContainSingle().Which.Should().Contain($"'{slug}'").And.Contain("deleted query");
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle().Subject;
        stored.Name.Should().Be("New");
        stored.DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_query_the_route_would_refuse_is_an_error_of_the_section_and_nothing_in_the_document_is_written()
    {
        var w = await _kit.WorldAsync();
        var (good, bad) = (Slug(), Slug());
        var document = Document((good, Rows(w.Type.Name)), (bad, Rows("ghost-type")));

        var (_, plan) = await PlanAsync(w.Admin, document);
        var (applied, _) = await ApplyAsync(w.Admin, document);

        QueryLines(plan, "errors").Should().ContainSingle().Which.Should().StartWith($"'{bad}': ");
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty("the document is applied whole or not at all");
    }

    [Fact]
    public async Task A_slug_property_is_allowed_only_when_it_is_the_key_and_a_property_a_query_does_not_have_is_named()
    {
        var w = await _kit.WorldAsync();
        var (key, other) = (Slug(), Slug());
        var asKey = new Dictionary<string, object?>(Rows(w.Type.Name)) { ["slug"] = key };
        var elsewhere = new Dictionary<string, object?>(Rows(w.Type.Name)) { ["slug"] = other };
        var typo = new Dictionary<string, object?>(Rows(w.Type.Name)) { ["feilds"] = new[] { "Title" } };

        var (_, same) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object> { [key] = asKey } });
        var (_, differs) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object> { [key] = elsewhere } });
        var (_, misspelt) = await PlanAsync(w.Admin, new { version = 1, queries = new Dictionary<string, object> { [key] = typo } });

        QueryLines(same, "errors").Should().BeEmpty("the control: a slug that is the key is allowed");
        QueryLines(differs, "errors").Should().ContainSingle().Which.Should().Contain("slug").And.Contain($"'{key}'");
        QueryLines(misspelt, "errors").Should().ContainSingle().Which.Should().Contain("feilds").And.Contain("no such property");
    }

    [Fact]
    public async Task The_engine_asks_for_manage_queries_to_read_and_write_the_section_and_manage_config_alone_is_not_enough()
    {
        var w = await _kit.WorldAsync();
        var slug = Slug();
        await SaveOkAsync(w.Admin, slug, Rows(w.Type.Name, "Kept"));
        var queriesOnly = await _kit.Config.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageQueries);
        var configOnly = await _kit.Config.Screens.RoleAsync(w.Tenant, null, SystemCapabilities.ManageConfig);
        var changed = ScreenConfigKit.Json(new { version = 1, queries = new Dictionary<string, object> { [slug] = Rows(w.Type.Name, "Changed") } });
        var removed = ScreenConfigKit.Json(new { version = 1, queries = new Dictionary<string, object>() });
        using var scope = _kit.Config.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var holder = ConfigCaller.ForUser(await _kit.Config.PersonAsync(w.Tenant, queriesOnly.Id));
        var lacking = ConfigCaller.ForUser(await _kit.Config.PersonAsync(w.Tenant, configOnly.Id));

        var seen = await engine.ExportAsync(holder, ["queries"], Ct);
        var hidden = await engine.ExportAsync(lacking, ["queries"], Ct);
        var refusedPlan = await engine.RunAsync(changed, lacking, apply: false, allowDestructive: false, Ct);
        var refusedApply = await engine.RunAsync(changed, lacking, apply: true, allowDestructive: false, Ct);
        var refusedRemoval = await engine.RunAsync(removed, lacking, apply: true, allowDestructive: true, Ct);
        var storedAfterRefusals = await _kit.StoredAsync(w.Tenant);
        var changedByHolder = await engine.RunAsync(changed, holder, apply: true, allowDestructive: false, Ct);
        var removedByHolder = await engine.RunAsync(removed, holder, apply: true, allowDestructive: true, Ct);

        seen.Withheld.Should().BeEmpty();
        seen.Sections.Keys.Should().Contain("queries", "the control: a holder of manage_queries alone reads the section");
        hidden.Withheld.Should().Equal("queries");
        foreach (var refused in new[] { refusedPlan, refusedApply, refusedRemoval })
        {
            refused.StatusCode.Should().Be(403);
            refused.Response.Refusals.Should().Equal(["The 'queries' section needs the 'manage_queries' capability, which this caller is missing."]);
        }

        storedAfterRefusals.Should().ContainSingle().Which.Name.Should().Be("Kept", "a holder of manage_config alone changed and removed nothing");
        changedByHolder.StatusCode.Should().Be(200);
        removedByHolder.StatusCode.Should().Be(200);
        (await _kit.StoredAsync(w.Tenant)).Should().ContainSingle().Which.DeletedAt.Should().NotBeNull("the control: a holder of manage_queries alone removed the query");
    }

    [Fact]
    public async Task A_caller_that_is_not_a_signed_in_person_is_refused_a_document_that_holds_a_query_and_a_seed_file_skips_the_section()
    {
        var w = await _kit.WorldAsync();
        var document = ScreenConfigKit.Json(Document((Slug(), Rows(w.Type.Name))));
        using var scope = _kit.Config.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();

        var host = await engine.RunAsync(document, ConfigCaller.System, apply: true, allowDestructive: false, Ct);
        var (_, skipped) = await engine.ApplyAsHostAsync(document, Ct);

        host.Response.Sections.Should().ContainSingle(s => s.Section == "queries").Which.Refusals
            .Should().Equal(["A saved query is checked against what the person who saves it may read, so a document that holds one needs a signed-in caller."]);
        skipped.Should().Equal(["queries: written for a signed-in caller, so it is applied with POST /api/config/apply"]);
        (await _kit.StoredAsync(w.Tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_section_is_not_applied_in_a_config_test_run_and_the_note_says_so()
    {
        using var scope = fixture.Services.CreateScope();
        var providers = scope.ServiceProvider.GetServices<IConfigProvider>().ToList();
        var queries = providers.Single(p => p.Section == "queries");
        var tenantHas = ScreenConfigKit.Json(new { version = 1, queries = new Dictionary<string, object> { ["held"] = new { name = "Held", contentType = "x", fields = new[] { "Title" } } } });
        var real = new ConfigExportResponse();
        real.Sections["queries"] = tenantHas.GetProperty("queries");
        var candidate = new ParsedConfig(new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(), []);

        var (document, notes) = barakoCMS.Features.Config.Test.ConfigTestOverlay.Build(real, candidate, providers);

        queries.AppliesAsHost.Should().BeFalse("a query is checked for the person who saves it");
        document.TryGetProperty("queries", out _).Should().BeFalse("the scratch tenant does not get the section");
        notes.Should().Contain("queries: not applied in a test run, since it is written for a signed-in caller.");
    }
}
