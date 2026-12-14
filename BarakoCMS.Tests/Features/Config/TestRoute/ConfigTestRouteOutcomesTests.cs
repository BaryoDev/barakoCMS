using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// What a case can expect of what a run left in the scratch tenant: the entries a workflow made, the messages a Publish
/// step stored, the builds a BuildHook step left pending, and the rows of a saved query. Nothing stored is sent or fired.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender. The class makes scratch tenants and
/// holds the deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteOutcomesTests
{
    private const string Flow = "ticket-notify";

    private const string OpenTickets = "open-tickets";

    /// <summary>The most rows of one kind a case reads.</summary>
    private const int ReadBound = 100;

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteOutcomesTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost() => new(_fixture);

    private static Dictionary<string, object> Flows(params object[] actions) => new() { [Flow] = Workflow(actions) };

    private static JsonElement FailureAt(JsonElement result, string path) =>
        result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path);

    private static (string? Expected, string? Actual) Pair(JsonElement failure) =>
        (failure.GetProperty("expected").GetString(), failure.GetProperty("actual").GetString());

    /// <summary>
    /// A case that saves a new ticket titled A. Its data is a dictionary, so the field keeps the case it is spelled in:
    /// an anonymous object is written with a lower case first letter, and a template naming <c>data.Title</c> would not find it.
    /// </summary>
    private static Dictionary<string, object> TicketCase(object expect, object? given = null)
    {
        var body = new Dictionary<string, object>
        {
            ["when"] = new { @event = "save", entry = "t1", type = "ticket", data = new Dictionary<string, object> { ["Title"] = "A" } },
            ["expect"] = expect,
        };
        if (given is not null)
        {
            body["given"] = given;
        }

        return body;
    }

    private static Dictionary<string, object> GivenTicket(string reference, string title) => new()
    {
        ["ref"] = reference,
        ["type"] = "ticket",
        ["data"] = new Dictionary<string, object> { ["Title"] = title },
    };

    private static object Given(params Dictionary<string, object>[] entries) => new { entries };

    [Fact]
    public async Task Entries_a_workflow_made_are_matched_by_type_and_data_and_the_ones_the_case_gives_are_not_among_them()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, ConfigCallers.Type("note", ("Title", "string")));
        var flows = Flows(Step("CreateEntry", new() { ["ContentType"] = "note", ["Data.Title"] = "Follow up {{data.Title}}" }));
        var given = Given(GivenTicket("t0", "Old"));
        var document = Document(
            flows,
            ("makes-a-note", TicketCase(new { created = new[] { new { type = "note", data = new Dictionary<string, object> { ["Title"] = "Follow up A" } } } }, given)),
            ("wrong-title", TicketCase(new { created = new[] { new { type = "note", data = new Dictionary<string, object> { ["Title"] = "Other" } } } }, given)),
            ("wrong-type", TicketCase(new { created = new[] { new { type = "ticket", data = new Dictionary<string, object> { ["Title"] = "Follow up A" } } } }, given)),
            ("expects-none", TicketCase(new { none = new[] { "created" } }, given)));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var made = CaseOf(body, "makes-a-note");
        made.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var listed = made.GetProperty("captured").GetProperty("created").EnumerateArray().Should().ContainSingle("the given and saved tickets are not made by a workflow").Subject;
        listed.GetProperty("type").GetString().Should().Be("note");
        listed.GetProperty("data").GetProperty("Title").GetString().Should().Be("Follow up A");
        Pair(FailureAt(CaseOf(body, "wrong-title"), "created[0].data.Title")).Should().Be(("Other", "Follow up A"));
        Pair(FailureAt(CaseOf(body, "wrong-type"), "created[0].type")).Should().Be(("ticket", "note"));
        Pair(FailureAt(CaseOf(body, "expects-none"), "none.created")).Should().Be(("none sent", "1 sent"));
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task Messages_a_publish_step_stored_are_matched_by_topic_type_and_body_and_none_is_sent()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var publish = Step("Publish", new()
        {
            ["Url"] = "https://example.com/events",
            ["Topic"] = "tickets",
            ["MessageType"] = "ticket.created",
            ["Payload"] = "{\"title\":\"{{data.Title}}\"}",
        });
        var document = Document(
            Flows(publish),
            ("stores-one", TicketCase(new { published = new[] { new { topic = "tickets", messageType = "ticket.created", bodyContains = "\"title\":\"A\"" } } })),
            ("wrong-topic", TicketCase(new { published = new[] { new { topic = "orders" } } })),
            ("expects-none", TicketCase(new { none = new[] { "published" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var stored = CaseOf(body, "stores-one");
        stored.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        stored.GetProperty("captured").GetProperty("published").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("messageType").GetString().Should().Be("ticket.created");
        Pair(FailureAt(CaseOf(body, "wrong-topic"), "published[0].topic")).Should().Be(("orders", "tickets"));
        FailureAt(CaseOf(body, "expects-none"), "none.published").GetProperty("actual").GetString().Should().Be("1 sent");
        host.Real.Total.Should().Be(0, "the message stayed in the outbox of the scratch tenant");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task Builds_a_buildhook_step_left_pending_are_matched_by_preset_and_address_and_the_rest_of_the_address_is_not_returned()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, ConfigCallers.Type("note", ("Title", "string")));
        var build = Step("BuildHook", new() { ["Preset"] = "netlify", ["Url"] = "https://api.netlify.com/build_hooks/SECRETHOOKID1" });
        var document = Document(
            Flows(build),
            ("a-builds", Case(new { builds = new[] { new { preset = "netlify", urlContains = "build_hooks" } } })),
            ("b-wrong-address", Case(new { builds = new[] { new { urlContains = "elsewhere" } } })),
            ("c-nothing-left-over", CaseFor("note", "B", new { none = new[] { "builds" } })),
            ("d-expects-none", Case(new { none = new[] { "builds" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var pending = CaseOf(body, "a-builds");
        pending.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        pending.GetProperty("captured").GetProperty("builds").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("host").GetString().Should().Be("api.netlify.com");
        Pair(FailureAt(CaseOf(body, "b-wrong-address"), "builds[0].urlContains")).Should().Be(("elsewhere", "api.netlify.com"));
        CaseOf(body, "c-nothing-left-over").GetProperty("passed").GetBoolean().Should().BeTrue("the build of the first case was removed with it: " + body);
        FailureAt(CaseOf(body, "d-expects-none"), "none.builds").GetProperty("actual").GetString().Should().Be("1 sent");
        body.ToString().Should().NotContain("SECRETHOOKID1");
        host.Real.Total.Should().Be(0, "the build was left pending and never fired");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    private static async Task StoreOpenTicketsAsync(ConfigTestHost host, string tenant) =>
        await host.Callers.StoreInTenantAsync(tenant, new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Open tickets", Slug = OpenTickets, ContentType = "ticket", Fields = ["Title"],
        });

    [Fact]
    public async Task The_rows_of_a_saved_query_are_counted_in_the_scratch_tenant_and_the_real_tenant_keeps_its_own()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await StoreOpenTicketsAsync(host, tenant);
        await host.Callers.StoreInTenantAsync(tenant, new Content { Id = Guid.NewGuid(), ContentType = "ticket", Data = new() { ["Title"] = "The tenant's own" } });
        var before = await host.CountsAsync(tenant);
        var given = Given(GivenTicket("t0", "One"), GivenTicket("t9", "Two"));
        var document = Document(
            null,
            ("three-rows", Case(new { queries = new[] { new { query = OpenTickets, rows = 3 } } }, given)),
            ("one-row", Case(new { queries = new[] { new { query = OpenTickets, rows = 1 } } }, given)));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var counted = CaseOf(body, "three-rows");
        counted.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var listed = counted.GetProperty("captured").GetProperty("queries").EnumerateArray().Should().ContainSingle().Subject;
        (listed.GetProperty("query").GetString(), listed.GetProperty("rows").GetInt32()).Should().Be((OpenTickets, 3), "two given and one saved, and not the tenant's own");
        Pair(FailureAt(CaseOf(body, "one-row"), "queries[0].rows")).Should().Be(("1", "3"));
        var after = await host.CountsAsync(tenant);
        after.Where(c => before.GetValueOrDefault(c.Key) != c.Value).Select(c => c.Key).Should().Equal(new[] { typeof(AuditEvent).FullName }, "the audit entry is the one thing written");
        (await host.Callers.InTenantAsync(tenant, s => s.Query<QueryDefinition>().CountAsync(Ct))).Should().Be(1);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_case_that_expects_the_rows_of_a_query_the_tenant_lacks_is_not_run_and_never_passes()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("ghost", Case(new { queries = new[] { new { query = "ghost-query", rows = 0 } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "ghost");
        result.GetProperty("notRun").GetBoolean().Should().BeTrue();
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        result.GetProperty("reason").GetString().Should().Contain("ghost-query");
        body.GetProperty("notRun").GetInt32().Should().Be(1);
        body.GetProperty("passed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_saved_query_of_another_tenant_is_not_copied_and_the_case_that_names_it_is_not_run()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var other = await host.Callers.TenantAsync();
        await host.Callers.StoreInTenantAsync(other, new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Secret report", Slug = "secret-report", ContentType = "ticket", Fields = ["Title"],
        });
        var document = Document(null, ("other-tenants", Case(new { queries = new[] { new { query = "secret-report", rows = 0 } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "other-tenants");
        result.GetProperty("notRun").GetBoolean().Should().BeTrue("the caller's tenant has no such query: " + body);
        var marker = result.GetProperty("captured").GetProperty("queries").EnumerateArray().Should().ContainSingle(
            "the only entry is the one that says the query is not in the test tenant, and a copy that ran would have rows and no such text").Subject;
        (marker.GetProperty("query").GetString(), marker.GetProperty("rows").GetInt32()).Should().Be(("secret-report", 0));
        marker.GetProperty("refusal").GetString().Should().Contain("not in the test tenant");
        (await host.Callers.InTenantAsync(other, s => s.Query<QueryDefinition>().CountAsync(Ct))).Should().Be(1, "the other tenant keeps its query");
    }

    [Fact]
    public async Task A_deleted_saved_query_is_not_one_the_tenant_has_for_the_run_or_the_plan()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Old", Slug = "old-tickets", ContentType = "ticket", Fields = ["Title"], DeletedAt = DateTime.UtcNow,
        });
        var document = Document(null, ("deleted", Case(new { queries = new[] { new { query = "old-tickets", rows = 0 } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "deleted");
        result.GetProperty("notRun").GetBoolean().Should().BeTrue(body.ToString());
        result.GetProperty("reason").GetString().Should().Contain("old-tickets").And.Contain("deleted");
    }

    [Fact]
    public async Task A_query_that_needs_a_parameter_is_refused_in_a_case_and_the_failure_says_so()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "By title", Slug = "by-title", ContentType = "ticket", Fields = ["Title"],
            Filters = [new QueryFilter { Field = "Title", Op = "eq", Param = "data.Title" }],
        });
        var document = Document(null, ("needs-a-value", Case(new { queries = new[] { new { query = "by-title", rows = 0 } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "needs-a-value");
        result.GetProperty("passed").GetBoolean().Should().BeFalse("a query that did not run has no rows to match: " + body);
        var (expected, actual) = Pair(FailureAt(result, "queries[0]"));
        expected.Should().Contain("by-title");
        actual.Should().Contain("refused").And.Contain("@data.Title");
    }

    [Fact]
    public async Task A_caller_without_manage_queries_is_refused_when_a_case_expects_the_rows_of_a_query()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        await StoreOpenTicketsAsync(host, tenant);
        var basics = new[] { SystemCapabilities.ManageConfig, SystemCapabilities.ManageContentTypes, SystemCapabilities.RunWorkflows };
        var without = await HoldingAsync(host, tenant, basics);
        var with = await HoldingAsync(host, tenant, [.. basics, SystemCapabilities.ManageQueries]);
        var document = Document(null, ("counts", Case(new { queries = new[] { new { query = OpenTickets, rows = 1 } } })));

        var (refused, refusedBody) = await PostAsync(without, document);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refusedBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().Contain(r => r!.Contains("manage_queries"));
        host.Slugs.Should().BeEmpty("a refused call makes no scratch tenant");

        var (allowed, allowedBody) = await PostAsync(with, document);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        CaseOf(allowedBody, "counts").GetProperty("passed").GetBoolean().Should().BeTrue(allowedBody.ToString());
    }

    [Fact]
    public async Task Rows_past_the_read_bound_fail_the_case_and_are_counted_and_not_listed()
    {
        await using var host = new ConfigTestHost(_fixture, new Dictionary<string, string?> { ["Config:Tests:MaxActionsPerCase"] = "500", ["Config:Tests:CaseTimeoutSeconds"] = "100" });
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, ConfigCallers.Type("note", ("Title", "string")));
        var steps = Enumerable.Range(0, ReadBound + 1)
            .Select(i => Step("CreateEntry", new() { ["ContentType"] = "note", ["Data.Title"] = $"Note {i}" })).ToArray();
        var document = Document(Flows(steps), ("makes-many", Case(new { none = new[] { "sms" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "makes-many");
        result.GetProperty("truncated").GetBoolean().Should().BeTrue();
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        FailureAt(result, "created").GetProperty("actual").GetString().Should().Contain("more than 100");
        var captured = result.GetProperty("captured");
        captured.GetProperty("created").GetArrayLength().Should().Be(20, "twenty of a kind are listed");
        captured.GetProperty("omitted").GetInt32().Should().Be(ReadBound - 20, "the rest of the hundred that were read are counted");
    }

    [Fact]
    public async Task More_saved_queries_than_a_call_copies_are_refused_before_a_scratch_tenant_is_made()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var cases = Enumerable.Range(0, 11).Select(c => ($"case-{c:00}", (object)Case(new
        {
            queries = Enumerable.Range(0, 10).Select(q => new { query = $"query-{c:00}-{q}", rows = 0 }).ToArray(),
        }))).ToArray();

        var (response, body) = await PostAsync(client, Document(null, cases));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().ContainSingle().Which.Should().Contain("110").And.Contain("100");
        host.Slugs.Should().BeEmpty("a refused call makes no scratch tenant");
    }

    [Fact]
    public async Task The_plan_notes_a_saved_query_a_case_names_that_the_tenant_lacks_and_not_one_it_has()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await StoreOpenTicketsAsync(host, tenant);
        await host.Callers.StoreInTenantAsync(tenant, new QueryDefinition
        {
            Id = Guid.NewGuid(), Name = "Old", Slug = "old-tickets", ContentType = "ticket", Fields = ["Title"], DeletedAt = DateTime.UtcNow,
        });
        var document = new
        {
            version = 1,
            tests = new Dictionary<string, object>
            {
                ["real-query"] = Case(new { queries = new[] { new { query = OpenTickets, rows = 1 } } }),
                ["ghost-query"] = Case(new { queries = new[] { new { query = "ghost-query", rows = 0 } } }),
                ["deleted-query"] = Case(new { queries = new[] { new { query = "old-tickets", rows = 0 } } }),
            },
        };

        var (response, plan) = await ConfigCallers.PlanAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        var notes = plan.GetProperty("sections").EnumerateArray().Single(s => s.GetProperty("section").GetString() == "tests")
            .GetProperty("notes").EnumerateArray().Select(n => n.GetString()).ToList();
        notes.Should().HaveCount(2, "the query the tenant has is not noted, and a deleted one is not one it has");
        notes.Should().Contain(n => n!.StartsWith("'ghost-query': ") && n.Contains("'ghost-query'") && n.Contains("not run"));
        notes.Should().Contain(n => n!.StartsWith("'deleted-query': ") && n.Contains("'old-tickets'") && n.Contains("not run"));
    }

    private async Task<HttpClient> HoldingAsync(ConfigTestHost host, string tenant, params string[] capabilities)
    {
        var role = await host.Callers.RoleAsync(capabilities);
        return await host.Callers.ClientAsync(tenant, [role], host: host.Host);
    }
}
