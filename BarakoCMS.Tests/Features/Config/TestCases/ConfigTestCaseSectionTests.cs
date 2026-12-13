using System.Net;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Config.Packages;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;

namespace BarakoCMS.Tests.Features.Config.TestCases;

/// <summary>
/// The <c>tests</c> section of a config document (#1205): cases are checked on plan and apply,
/// stored per tenant, exported back in key order, and a document without the section behaves as it
/// did before the section existed.
/// </summary>
[Collection("Integration1")]
public class ConfigTestCaseSectionTests
{
    private const string Ticket = "ticket";
    private const string CaseKey = "broken-case";

    private const string GhostGiven = """ "given": { "entries": [ { "ref": "t1", "type": "ghost" } ] } """;
    private const string Given = """ "given": { "entries": [ { "ref": "t1", "type": "ticket" } ] } """;
    private const string When = """ "when": { "event": "save", "entry": "t1" } """;
    private const string Expect = """ "expect": { "none": [ "sms" ] } """;

    private readonly IntegrationTestFixture _fixture;
    private readonly ConfigCallers _callers;

    public ConfigTestCaseSectionTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _callers = new ConfigCallers(fixture);
    }

    private async Task<(string Tenant, HttpClient Client)> NewTenantAsync(bool withTicket = true)
    {
        var tenant = await _callers.TenantAsync();
        if (withTicket)
        {
            await _callers.StoreInTenantAsync(tenant, Type(Ticket, ("Title", "string")));
        }

        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    /// <summary>A case that breaks no rule in a tenant that has a <c>ticket</c> type. Saving the entry leaves it published.</summary>
    private static object ValidCase(string description = "Saving a ticket keeps it published") => new
    {
        description,
        given = new { entries = new[] { new { @ref = "t1", type = Ticket, status = "Published", data = new { Title = "A", total = 120, nested = new { list = new[] { 1, 2 } } } } } },
        when = new { @event = "save", entry = "t1", data = new { Title = "B" } },
        expect = new { entries = new[] { new { @ref = "t1", status = "Published" } }, none = new[] { "emails" } },
    };

    private static Dictionary<string, object> Tests(params (string Key, object Body)[] cases) => new()
    {
        ["version"] = 1,
        ["tests"] = cases.ToDictionary(c => c.Key, c => c.Body),
    };

    private static string[] SectionErrors(JsonElement plan, string section = "tests") => SectionLines(plan, "errors", section);

    private static string[] SectionNotes(JsonElement plan, string section = "tests") => SectionLines(plan, "notes", section);

    private static string[] SectionLines(JsonElement plan, string kind, string section) =>
        plan.GetProperty("sections").EnumerateArray()
            .Where(s => s.GetProperty("section").GetString() == section)
            .SelectMany(s => s.GetProperty(kind).EnumerateArray())
            .Select(e => e.GetString()!)
            .ToArray();

    private async Task<List<ConfigTestCase>> StoredAsync(string tenant) =>
        (await _callers.InTenantAsync(tenant, s => s.Query<ConfigTestCase>().ToListAsync(Ct)))!.ToList();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task A_document_without_tests_plans_applies_and_exports_as_it_did_before_the_section_existed()
    {
        var (tenant, client) = await NewTenantAsync(withTicket: false);
        var type = TestNames.Compact("plain");
        var document = new { version = 1, contentTypes = new Dictionary<string, object> { [type] = Type(type, ("Title", "string")) } };

        var (planned, plan) = await PlanAsync(client, document);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        plan.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("section").GetString())
            .Should().Equal("contentTypes");

        var (applied, body) = await ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeTrue();

        var (_, export) = await ExportAsync(client);
        export.GetProperty("contentTypes").EnumerateObject().Should().NotBeEmpty("the control: the export holds what was applied");
        export.TryGetProperty("tests", out _).Should().BeFalse("a tenant with no cases exports without the key, byte for byte as before");
        var (_, named) = await ExportAsync(client, "tests");
        named.TryGetProperty("tests", out _).Should().BeFalse("asking for the section by name does not make an empty one");
        (await StoredAsync(tenant)).Should().BeEmpty();

        var (_, second) = await PlanAsync(client, document);
        second.GetProperty("isEmpty").GetBoolean().Should().BeTrue(second.ToString());
    }

    [Fact]
    public async Task A_plan_names_the_case_it_would_create_and_stores_nothing()
    {
        var (tenant, client) = await NewTenantAsync();

        var (response, plan) = await PlanAsync(client, Tests(("ticket-saved", ValidCase())));

        response.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Changes(plan).Should().Equal("tests/ticket-saved create");
        plan.GetProperty("applied").GetBoolean().Should().BeFalse();
        (await StoredAsync(tenant)).Should().BeEmpty("a plan runs the apply in a transaction it rolls back");
    }

    [Fact]
    public async Task Cases_round_trip_through_export_and_apply_and_a_second_plan_is_empty()
    {
        var (source, sourceClient) = await NewTenantAsync();
        var target = await _callers.TenantAsync();
        var sent = ValidCase();
        (await ApplyAsync(sourceClient, Tests(("ticket-saved", sent), ("ticket-again", ValidCase("Saving again"))))).Response
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, exported) = await ExportAsync(sourceClient, "contentTypes,tests");
        exported.GetProperty("tests").EnumerateObject().Select(p => p.Name).Should().Equal("ticket-again", "ticket-saved");
        JsonElement.DeepEquals(exported.GetProperty("tests").GetProperty("ticket-saved"), Json(sent))
            .Should().BeTrue("the export carries the case as it was sent, data included: " + exported);

        var targetClient = await _callers.SuperAdminAsync(target);
        var (applied, plan) = await ApplyAsync(targetClient, exported);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Changes(plan).Should().Contain(new[] { "contentTypes/ticket create", "tests/ticket-again create", "tests/ticket-saved create" });
        (await StoredAsync(target)).Select(c => c.Key).Should().BeEquivalentTo("ticket-again", "ticket-saved");
        (await StoredAsync(source)).Should().HaveCount(2);

        var (_, second) = await PlanAsync(targetClient, exported);
        second.GetProperty("isEmpty").GetBoolean().Should().BeTrue(second.ToString());
    }

    [Fact]
    public async Task A_description_is_stored_trimmed_and_a_second_plan_of_the_same_document_is_empty()
    {
        var (tenant, client) = await NewTenantAsync();
        var document = Tests(("ticket-saved", ValidCase("  padded  ")));

        (await ApplyAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredAsync(tenant)).Should().ContainSingle().Which.Body.Description.Should().Be("padded");
        var (_, second) = await PlanAsync(client, document);
        second.GetProperty("isEmpty").GetBoolean().Should().BeTrue(second.ToString());
    }

    [Fact]
    public async Task An_export_writes_the_cases_in_key_order_whatever_order_they_were_stored_in()
    {
        var (tenant, client) = await NewTenantAsync();
        foreach (var key in new[] { "zeta-case", "mid-case", "alpha-case" })
        {
            await _callers.StoreInTenantAsync(tenant, new ConfigTestCase { Id = Guid.NewGuid(), Key = key, Body = new TestCaseBody { Description = key } });
        }

        var (_, export) = await ExportAsync(client, "tests");

        export.GetProperty("tests").EnumerateObject().Select(p => p.Name).Should().Equal("alpha-case", "mid-case", "zeta-case");
    }

    [Theory]
    [InlineData("{" + GhostGiven + "," + When + "," + Expect + "}", "given.entries[0].type", "'ghost'")]
    [InlineData("{" + Given + "," + When + "," + """ "expect": { "runs": [ { "workflow": "no-such-flow" } ] } """ + "}", "expect.runs[0].workflow", "'no-such-flow'")]
    [InlineData("{" + Given + "," + When + "," + """ "expect": { "requests": [ { "request": "Not A Slug" } ] } """ + "}", "expect.requests[0].request", "slug")]
    [InlineData("{" + Given + "," + """ "when": { "event": "teleport", "entry": "t1" } """ + "," + Expect + "}", "when.event", "Known events: save")]
    [InlineData("{" + Given + "," + When + "," + Expect + "," + """ "bogus": 1 """ + "}", "bogus", "no such field")]
    [InlineData("{" + Given + "," + When + "," + Expect + "," + """ "asUser": "ana" """ + "}", "asUser", "no such field")]
    public async Task A_case_that_is_refused_is_refused_on_plan_and_apply_naming_the_case_and_the_field(string json, string field, string reason)
    {
        var (tenant, client) = await NewTenantAsync();
        var document = Tests((CaseKey, JsonDocument.Parse(json).RootElement.Clone()));

        var (planned, plan) = await PlanAsync(client, document);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        var errors = SectionErrors(plan);
        errors.Should().ContainSingle(plan.ToString());
        errors[0].Should().StartWith($"'{CaseKey}': {field}: ").And.Contain(reason);

        var (applied, body) = await ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        (await StoredAsync(tenant)).Should().BeEmpty("a refused apply stores nothing");
    }

    private const string NamingTenantThings = """
        { "given": { "entries": [ { "ref": "t1", "type": "ticket" } ], "responses": { "notify-erp": { "status": 200 } } },
          "when": { "event": "save", "entry": "t1" },
          "expect": { "runs": [ { "workflow": "ticket-flow", "status": "Succeeded" } ], "requests": [ { "request": "notify-erp", "method": "POST" } ] } }
        """;

    private Task SeedWorkflowAndRequestAsync(string tenant, Guid? workflowId = null) => _callers.StoreInTenantAsync(tenant,
        new WorkflowDefinition { Id = workflowId ?? Guid.NewGuid(), Name = "ticket-flow", TriggerContentType = Ticket, TriggerEvent = "Created" },
        new RequestDefinition { Id = Guid.NewGuid(), Name = "Notify", Slug = "notify-erp", ConnectorSlug = "crm" });

    [Fact]
    public async Task A_case_naming_what_the_tenant_already_has_is_accepted()
    {
        var (tenant, client) = await NewTenantAsync();
        await SeedWorkflowAndRequestAsync(tenant);
        var document = Tests((CaseKey, JsonDocument.Parse(NamingTenantThings).RootElement.Clone()));

        var (_, plan) = await PlanAsync(client, document);
        SectionNotes(plan).Should().BeEmpty("the tenant has the request, so there is nothing to note");
        var (response, body) = await ApplyAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be(CaseKey);
    }

    [Fact]
    public async Task A_workflow_of_another_tenant_does_not_count_and_a_request_of_another_tenant_is_only_noted()
    {
        var (other, _) = await NewTenantAsync();
        await SeedWorkflowAndRequestAsync(other);
        var (tenant, client) = await NewTenantAsync();
        var document = Tests((CaseKey, JsonDocument.Parse(NamingTenantThings).RootElement.Clone()));

        var (response, body) = await ApplyAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        SectionErrors(body).Should().ContainSingle().Which.Should().StartWith($"'{CaseKey}': expect.runs[0].workflow: ").And.Contain("'ticket-flow'");
        (await StoredAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_case_naming_a_request_the_tenant_does_not_have_plans_and_applies_and_the_plan_notes_it()
    {
        var (tenant, client) = await NewTenantAsync();
        await _callers.StoreInTenantAsync(tenant, new WorkflowDefinition { Id = Guid.NewGuid(), Name = "ticket-flow", TriggerContentType = Ticket, TriggerEvent = "Created" });
        var (other, _) = await NewTenantAsync();
        await _callers.StoreInTenantAsync(other, new RequestDefinition { Id = Guid.NewGuid(), Name = "Notify", Slug = "notify-erp", ConnectorSlug = "crm" });
        var document = Tests((CaseKey, JsonDocument.Parse(NamingTenantThings).RootElement.Clone()));

        var (planned, plan) = await PlanAsync(client, document);

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().BeEmpty();
        Changes(plan).Should().Equal($"tests/{CaseKey} create");
        SectionNotes(plan).Should().ContainSingle().Which.Should().StartWith($"'{CaseKey}': ").And.Contain("'notify-erp'").And.Contain("fails when it is run");
        var (applied, body) = await ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be(CaseKey);
    }

    [Fact]
    public async Task A_request_that_was_deleted_is_noted_as_missing_and_one_that_is_live_is_not()
    {
        var (tenant, client) = await NewTenantAsync();
        await _callers.StoreInTenantAsync(tenant,
            new RequestDefinition { Id = Guid.NewGuid(), Name = "Old", Slug = "old-request", ConnectorSlug = "crm", DeletedAt = DateTime.UtcNow },
            new RequestDefinition { Id = Guid.NewGuid(), Name = "Live", Slug = "live-request", ConnectorSlug = "crm" });
        var json = """
            { "given": { "entries": [ { "ref": "t1", "type": "ticket" } ], "responses": { "old-request": { "status": 200 } } },
              "when": { "event": "save", "entry": "t1" },
              "expect": { "requests": [ { "request": "old-request" }, { "request": "live-request" } ] } }
            """;

        var (planned, plan) = await PlanAsync(client, Tests((CaseKey, JsonDocument.Parse(json).RootElement.Clone())));

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().BeEmpty();
        SectionNotes(plan).Should().ContainSingle().Which.Should().Contain("'old-request'").And.Contain("deleted");
    }

    [Fact]
    public async Task A_tenant_export_holding_a_case_that_names_a_request_applies_in_an_empty_tenant()
    {
        var (source, sourceClient) = await NewTenantAsync();
        await _callers.StoreInTenantAsync(source, new RequestDefinition { Id = Guid.NewGuid(), Name = "Notify", Slug = "notify-erp", ConnectorSlug = "crm" });
        var json = """
            { "given": { "entries": [ { "ref": "t1", "type": "ticket" } ], "responses": { "notify-erp": { "status": 200 } } },
              "when": { "event": "save", "entry": "t1" },
              "expect": { "requests": [ { "request": "notify-erp", "method": "POST" } ] } }
            """;
        (await ApplyAsync(sourceClient, Tests((CaseKey, JsonDocument.Parse(json).RootElement.Clone())))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var (_, exported) = await ExportAsync(sourceClient, "contentTypes,tests");
        var (target, targetClient) = await NewTenantAsync(withTicket: false);

        var (planned, plan) = await PlanAsync(targetClient, exported);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().BeEmpty("the empty tenant has no request, and a request is not part of a config document");
        SectionNotes(plan).Should().ContainSingle().Which.Should().Contain("'notify-erp'");

        var (applied, body) = await ApplyAsync(targetClient, exported);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await StoredAsync(target)).Should().ContainSingle().Which.Key.Should().Be(CaseKey);
    }

    [Fact]
    public async Task A_case_may_name_a_type_and_a_workflow_the_same_document_creates()
    {
        var (tenant, client) = await NewTenantAsync(withTicket: false);
        var type = TestNames.Compact("order");
        var workflow = TestNames.Compact("order-flow-");
        var document = new Dictionary<string, object>
        {
            ["version"] = 1,
            ["contentTypes"] = new Dictionary<string, object> { [type] = Type(type, ("Title", "string")) },
            ["workflows"] = new Dictionary<string, object>
            {
                [workflow] = new
                {
                    triggerContentTypes = new[] { type }, triggerEvents = new[] { "Created" },
                    actions = new[] { new { type = "Webhook", parameters = new Dictionary<string, string> { ["Url"] = "https://hooks.example.com/order" } } },
                },
            },
            ["tests"] = new Dictionary<string, object>
            {
                ["order-saved"] = new
                {
                    given = new { entries = new[] { new { @ref = "o1", type } } },
                    when = new { @event = "save", entry = "o1" },
                    expect = new { runs = new[] { new { workflow, status = "Succeeded" } } },
                },
            },
        };

        var (response, body) = await ApplyAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        Changes(body).Should().Contain(new[] { $"contentTypes/{type} create", $"workflows/{workflow} create", "tests/order-saved create" });
        (await StoredAsync(tenant)).Should().ContainSingle();
    }

    [Fact]
    public void The_tests_section_runs_after_every_other_section()
    {
        using var scope = _fixture.Services.CreateScope();
        var providers = scope.ServiceProvider.GetServices<IConfigProvider>().ToList();

        var tests = providers.Single(p => p.Section == "tests");
        var others = providers.Where(p => p.Section != "tests").ToList();
        others.Should().NotBeEmpty();
        tests.Order.Should().BeGreaterThan(others.Max(p => p.Order), "a case is checked against what the sections before it staged");
    }

    [Fact]
    public async Task A_document_with_more_cases_than_the_bound_is_refused_and_one_at_the_bound_is_not()
    {
        var (tenant, client) = await NewTenantAsync();
        var at = Tests(Enumerable.Range(0, 200).Select(i => ($"case-{i:000}", ValidCase())).ToArray());
        var over = Tests(Enumerable.Range(0, 201).Select(i => ($"case-{i:000}", ValidCase())).ToArray());

        var (atResponse, atPlan) = await PlanAsync(client, at);
        atResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        SectionErrors(atPlan).Should().BeEmpty();
        Changes(atPlan).Should().HaveCount(200);

        var (overResponse, overPlan) = await PlanAsync(client, over);
        overResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        SectionErrors(overPlan).Should().ContainSingle().Which.Should().Contain("holds 201 cases").And.Contain("at most 200");
        Changes(overPlan).Should().BeEmpty("a document over the bound is not partly applied");
        (await ApplyAsync(client, over)).Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_case_left_out_of_the_section_is_a_destructive_change_that_needs_the_flag()
    {
        var (tenant, client) = await NewTenantAsync();
        (await ApplyAsync(client, Tests(("keep-case", ValidCase()), ("drop-case", ValidCase())))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var smaller = Tests(("keep-case", ValidCase()));

        var (_, plan) = await PlanAsync(client, smaller);
        Changes(plan).Should().Equal("tests/drop-case destructive");

        var (refused, refusedBody) = await ApplyAsync(client, smaller);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, refusedBody.ToString());
        (await StoredAsync(tenant)).Should().HaveCount(2);

        var (allowed, allowedBody) = await ApplyAsync(client, smaller, allowDestructive: true);
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be("keep-case");
    }

    [Fact]
    public async Task A_document_that_leaves_the_section_out_keeps_the_stored_cases()
    {
        var (tenant, client) = await NewTenantAsync();
        (await ApplyAsync(client, Tests(("keep-case", ValidCase())))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var type = TestNames.Compact("other");
        var elsewhere = new { version = 1, contentTypes = new Dictionary<string, object> { [type] = Type(type, ("Title", "string")) } };

        var (response, body) = await ApplyAsync(client, elsewhere, allowDestructive: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be("keep-case");
    }

    [Fact]
    public async Task A_changed_case_is_planned_as_a_change_naming_the_part_and_updates_the_same_row()
    {
        var (tenant, client) = await NewTenantAsync();
        (await ApplyAsync(client, Tests(("ticket-saved", ValidCase())))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var before = (await StoredAsync(tenant)).Single();
        var changed = Tests(("ticket-saved", new
        {
            description = "Saving a ticket keeps it published",
            given = new { entries = new[] { new { @ref = "t1", type = Ticket, status = "Published" } } },
            when = new { @event = "save", entry = "t1" },
            expect = new { none = new[] { "sms" } },
        }));

        var (_, plan) = await PlanAsync(client, changed);
        Changes(plan).Should().Equal("tests/ticket-saved change");
        plan.ToString().Should().Contain("expect changes").And.Contain("given changes");

        (await ApplyAsync(client, changed)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await StoredAsync(tenant)).Should().ContainSingle().Which;
        after.Id.Should().Be(before.Id, "a change updates the row and does not add one");
        after.Body.Expect!.None.Should().Equal("sms");
    }

    [Fact]
    public async Task A_case_row_carries_the_tenant_that_stored_it_and_a_tenant_reads_only_its_own()
    {
        var first = await _callers.TenantAsync();
        var second = await _callers.TenantAsync();
        await _callers.StoreInTenantAsync(first, new ConfigTestCase { Id = Guid.NewGuid(), Key = "same-key", Body = new TestCaseBody { Description = "first" } });
        await _callers.StoreInTenantAsync(second, new ConfigTestCase { Id = Guid.NewGuid(), Key = "same-key", Body = new TestCaseBody { Description = "second" } });

        (await StoredAsync(first)).Should().ContainSingle().Which.Body.Description.Should().Be("first");
        (await StoredAsync(second)).Should().ContainSingle().Which.Body.Description.Should().Be("second");

        await using var connection = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand(
            "select tenant_id || ':' || (data -> 'Body' ->> 'Description') from public.mt_doc_config_test_cases where tenant_id in (@a, @b) order by 1",
            connection);
        command.Parameters.AddWithValue("a", first);
        command.Parameters.AddWithValue("b", second);
        var rows = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(reader.GetString(0));
            }
        }

        rows.Should().BeEquivalentTo($"{first}:first", $"{second}:second");
    }

    [Fact]
    public async Task Cases_are_per_tenant_and_the_same_key_may_be_used_by_two_tenants()
    {
        var (first, firstClient) = await NewTenantAsync();
        var (second, secondClient) = await NewTenantAsync();
        (await ApplyAsync(firstClient, Tests(("shared-key", ValidCase("The first tenant's case"))))).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        var (_, plan) = await PlanAsync(secondClient, Tests(("shared-key", ValidCase("The second tenant's case"))));
        Changes(plan).Should().Equal("tests/shared-key create");
        var (_, export) = await ExportAsync(secondClient, "tests");
        export.TryGetProperty("tests", out _).Should().BeFalse("the other tenant's case is not this tenant's");

        (await ApplyAsync(secondClient, Tests(("shared-key", ValidCase("The second tenant's case"))))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApplyAsync(secondClient, Tests(("another-key", ValidCase())), allowDestructive: true)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredAsync(first)).Should().ContainSingle().Which.Body.Description.Should().Be("The first tenant's case");
        (await StoredAsync(second)).Select(c => c.Key).Should().BeEquivalentTo("another-key");
    }

    [Fact]
    public async Task A_solution_package_may_carry_a_case_that_names_a_request_the_tenant_lacks_and_install_stores_it()
    {
        var (tenant, client) = await NewTenantAsync(withTicket: false);
        var type = TestNames.Compact("package");
        var document = PackageCalls.Manifest("tests-starter", "1.0.0", null,
            PackageCalls.TypesSection(Type(type, ("Title", "string"))),
            ("tests", new Dictionary<string, object>
            {
                ["package-saved"] = new
                {
                    given = new { entries = new[] { new { @ref = "p1", type } } },
                    when = new { @event = "save", entry = "p1" },
                    expect = new { requests = new[] { new { request = "notify-erp" } } },
                },
            }));

        var (response, body) = await PackageCalls.PlanThenInstallAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be("package-saved");
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    public async Task A_number_the_store_cannot_write_is_refused_on_plan_and_apply_and_not_answered_with_a_500(string number)
    {
        var (tenant, client) = await NewTenantAsync();
        var broken = JsonDocument.Parse("{" + Given.Replace("\"type\": \"ticket\"", "\"type\": \"ticket\", \"data\": { \"lines\": [ { \"price\": " + number + " } ] }")
            + "," + When + "," + Expect + "}").RootElement.Clone();
        var document = Tests((CaseKey, broken));

        var (planned, plan) = await PlanAsync(client, document);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().ContainSingle().Which.Should()
            .StartWith($"'{CaseKey}': given.entries[0].data.lines[0].price: ").And.Contain("too large");

        var (applied, body) = await ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        (await StoredAsync(tenant)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_number_the_store_cannot_write_is_refused_for_a_case_that_is_already_stored()
    {
        var (tenant, client) = await NewTenantAsync();
        (await ApplyAsync(client, Tests((CaseKey, ValidCase())))).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var broken = JsonDocument.Parse("{" + Given + "," + """ "when": { "event": "save", "entry": "t1", "data": { "price": 1e400 } } """ + "," + Expect + "}").RootElement.Clone();

        var (planned, plan) = await PlanAsync(client, Tests((CaseKey, broken)));

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().ContainSingle().Which.Should().StartWith($"'{CaseKey}': when.data.price: ");
        (await StoredAsync(tenant)).Should().ContainSingle();
    }

    [Fact]
    public async Task Removing_what_a_stored_case_names_leaves_the_case_and_the_tenants_own_export_is_then_refused_naming_both()
    {
        var (tenant, client) = await NewTenantAsync();
        var workflowId = Guid.NewGuid();
        await SeedWorkflowAndRequestAsync(tenant, workflowId);
        (await ApplyAsync(client, Tests((CaseKey, JsonDocument.Parse(NamingTenantThings).RootElement.Clone())))).Response
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var (_, whole) = await ExportAsync(client, "tests");
        (await PlanAsync(client, whole)).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: before the removal the export applies");

        var removed = await client.DeleteAsync($"/api/workflows/{workflowId}", Ct);
        removed.IsSuccessStatusCode.Should().BeTrue(await removed.Content.ReadAsStringAsync(Ct));

        (await StoredAsync(tenant)).Should().ContainSingle().Which.Key.Should().Be(CaseKey, "removing the workflow does not touch the case");
        var (_, export) = await ExportAsync(client, "tests");
        export.GetProperty("tests").TryGetProperty(CaseKey, out _).Should().BeTrue();
        var (planned, plan) = await PlanAsync(client, export);
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        SectionErrors(plan).Should().ContainSingle().Which.Should()
            .StartWith($"'{CaseKey}': expect.runs[0].workflow: ").And.Contain("'ticket-flow'").And.Contain("no workflow");
        (await ApplyAsync(client, export)).Response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var (_, withoutCase) = await PlanAsync(client, new { version = 1, tests = new Dictionary<string, object>() });
        Changes(withoutCase).Should().Equal($"tests/{CaseKey} destructive");
    }

    [Fact]
    public async Task The_skipped_names_of_a_case_are_stored_trimmed_and_a_second_plan_is_empty()
    {
        var (tenant, client) = await NewTenantAsync();
        var json = """
            { "given": { "entries": [ { "ref": "t1", "type": "ticket" } ] },
              "when": { "event": "save", "entry": "t1" },
              "expect": { "none": [ "sms" ], "skipped": [ "  payments-capture  " ] } }
            """;
        var document = Tests((CaseKey, JsonDocument.Parse(json).RootElement.Clone()));

        (await ApplyAsync(client, document)).Response.StatusCode.Should().Be(HttpStatusCode.OK);

        (await StoredAsync(tenant)).Should().ContainSingle().Which.Body.Expect!.Skipped.Should().Equal("payments-capture");
        var (_, second) = await PlanAsync(client, document);
        second.GetProperty("isEmpty").GetBoolean().Should().BeTrue(second.ToString());
    }

    [Fact]
    public async Task The_bounds_come_from_the_settings_and_a_setting_changes_what_the_section_accepts()
    {
        var (tenant, _) = await NewTenantAsync();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Config:Tests:MaxCasesStored"] = "2",
            ["Config:Tests:MaxEntriesPerCase"] = "1",
        }).Build();
        var twoEntries = JsonDocument.Parse("""
            { "given": { "entries": [ { "ref": "a1", "type": "ticket" }, { "ref": "a2", "type": "ticket" } ] },
              "when": { "event": "save", "entry": "a1" }, "expect": { "none": [ "sms" ] } }
            """).RootElement.Clone();
        var oneEntry = Json(ValidCase());

        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        var provider = new TestCaseConfigProvider(session, settings);

        var many = await provider.PlanAsync(
            new Dictionary<string, JsonElement> { ["one"] = oneEntry, ["two"] = oneEntry, ["three"] = oneEntry }, ConfigCaller.System, Ct);
        var wide = await provider.PlanAsync(new Dictionary<string, JsonElement> { ["one"] = twoEntries }, ConfigCaller.System, Ct);
        var fine = await provider.PlanAsync(new Dictionary<string, JsonElement> { ["one"] = oneEntry, ["two"] = oneEntry }, ConfigCaller.System, Ct);

        many.Errors.Should().ContainSingle().Which.Should().Contain("holds 3 cases").And.Contain("at most 2").And.Contain("Config:Tests:MaxCasesStored");
        wide.Errors.Should().ContainSingle().Which.Should().Contain("given.entries").And.Contain("at most 1");
        fine.Errors.Should().BeEmpty();
        fine.Changes.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_notes_for_missing_requests_are_cut_at_fifty_and_the_last_one_counts_the_rest()
    {
        var (tenant, _) = await NewTenantAsync();
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        var provider = new TestCaseConfigProvider(session, new ConfigurationBuilder().Build());
        var desired = Enumerable.Range(0, 55).ToDictionary(
            i => $"case-{i:00}",
            i => JsonDocument.Parse($$"""
                { "given": { "entries": [ { "ref": "t1", "type": "ticket" } ] }, "when": { "event": "save", "entry": "t1" },
                  "expect": { "requests": [ { "request": "gone-{{i}}" } ] } }
                """).RootElement.Clone());

        var plan = await provider.PlanAsync(desired, ConfigCaller.System, Ct);

        plan.Errors.Should().BeEmpty();
        plan.Notes.Should().HaveCount(51);
        plan.Notes[0].Should().StartWith("'case-00': ");
        plan.Notes[50].Should().Be("5 more missing requests or saved queries are not listed.");
    }

    [Fact]
    public void The_host_runs_the_check_of_the_bounds_at_start()
    {
        _fixture.Services.GetServices<IHostedService>().OfType<ConfigTestOptionsCheck>().Should().ContainSingle();
    }
}
