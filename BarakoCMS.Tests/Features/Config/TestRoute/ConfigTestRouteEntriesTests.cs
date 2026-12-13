using System.Net;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The entries a case gives and the entries it expects: they are saved in the scratch tenant before the event and fire
/// nothing, a save of one of them is an update, what a case expects of them is read when the workflows have run, and the
/// bounds on what a case gives hold.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, as the other route tests are. The class makes scratch tenants and holds the
/// deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteEntriesTests
{
    private const string Flow = "ticket-notify";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteEntriesTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    /// <summary>An <c>order</c> type with a lifecycle, which a case can give an entry of in the state it likes.</summary>
    private static ContentTypeDefinition Order()
    {
        var type = ConfigCallers.Type("order", ("Title", "string"));
        type.Lifecycle = new LifecycleDefinition
        {
            States = ["New", "Paid"],
            InitialState = "New",
            Transitions = [new StateTransition { Name = "Pay", From = "New", To = "Paid" }],
        };
        return type;
    }

    private static Dictionary<string, object> GivenEntry(string reference, string type, string title, string? state = null, string? status = null)
    {
        var entry = new Dictionary<string, object>
        {
            ["ref"] = reference,
            ["type"] = type,
            ["data"] = new Dictionary<string, object> { ["Title"] = title },
        };
        if (state is not null)
        {
            entry["state"] = state;
        }

        if (status is not null)
        {
            entry["status"] = status;
        }

        return entry;
    }

    /// <summary>A case that gives these entries, saves a new ticket and expects what is given.</summary>
    private static Dictionary<string, object> GivenCase(object[] given, object expect) => new()
    {
        ["given"] = new { entries = given },
        ["when"] = new { @event = "save", entry = "t1", type = "ticket", data = new { Title = "A" } },
        ["expect"] = expect,
    };

    /// <summary>A case that gives a ticket and saves it again, with these values laid over it, or none.</summary>
    private static Dictionary<string, object> UpdateCase(object? data, object expect)
    {
        var when = new Dictionary<string, object> { ["event"] = "save", ["entry"] = "t0" };
        if (data is not null)
        {
            when["data"] = data;
        }

        return new() { ["given"] = new { entries = new[] { GivenEntry("t0", "ticket", "Given") } }, ["when"] = when, ["expect"] = expect };
    }

    private static Failure FailureAt(System.Text.Json.JsonElement result, string path) =>
        new(result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path));

    private readonly record struct Failure(System.Text.Json.JsonElement Element)
    {
        public string? Expected => Element.GetProperty("expected").GetString();

        public string? Actual => Element.GetProperty("actual").GetString();
    }

    /// <summary>Rewrites the one stored case in the scratch tenant once the configuration is applied, past the checks a document faces.</summary>
    private static void Rewrite(ConfigTestHost host, Action<TestCaseBody> change) =>
        host.Runner.AfterOverlay = async (scope, token) =>
        {
            var session = scope.Services.GetRequiredService<IDocumentSession>();
            var stored = await session.Query<ConfigTestCase>().FirstAsync(token);
            change(stored.Body);
            session.Store(stored);
            await session.SaveChangesAsync(token);
        };

    /// <summary>
    /// The events the scratch tenant holds when each case has ended. The entries are removed by then and their events are
    /// not, so a save that was not made leaves none.
    /// </summary>
    private static List<long> Saved(ConfigTestHost host)
    {
        var counts = new List<long>();
        host.Runner.AfterCase = async (scope, _, token) =>
            counts.Add(await scope.Services.GetRequiredService<IDocumentSession>().Events.QueryAllRawEvents().CountAsync(token));
        return counts;
    }

    [Fact]
    public async Task Entries_a_case_gives_are_saved_first_fire_no_workflow_and_are_what_the_case_expects_them_to_be()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Order());
        var workflows = new Dictionary<string, object>
        {
            [Flow] = Workflow(Mail("ops@example.test", "Ticket")),
            ["order-notify"] = WorkflowFor("order", Mail("ops@example.test", "Order")),
        };
        var given = new object[] { GivenEntry("o1", "order", "First", state: "Paid", status: "Published") };
        var document = Document(
            workflows,
            ("as-given", GivenCase(given, new
            {
                emails = new[] { new { subject = "Ticket" } },
                entries = new object[] { new { @ref = "o1", state = "Paid", status = "Published" }, new { @ref = "t1", status = "draft" } },
                runs = new[] { new { workflow = Flow, status = "Succeeded" } },
            })),
            ("wrong-state", GivenCase(given, new { entries = new[] { new { @ref = "o1", state = "New" } } })),
            ("wrong-status", GivenCase(given, new { entries = new[] { new { @ref = "o1", status = "Archived" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var passing = CaseOf(body, "as-given");
        passing.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        passing.GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(1, "the entry a case gives queued no workflow");
        passing.GetProperty("runs").GetArrayLength().Should().Be(1);
        body.GetProperty("notRun").GetInt32().Should().Be(0);

        var wrongState = CaseOf(body, "wrong-state");
        wrongState.GetProperty("passed").GetBoolean().Should().BeFalse();
        var state = FailureAt(wrongState, "entries[0].state");
        (state.Expected, state.Actual).Should().Be(("New", "Paid"));
        var wrongStatus = FailureAt(CaseOf(body, "wrong-status"), "entries[0].status");
        (wrongStatus.Expected, wrongStatus.Actual).Should().Be(("Archived", "Published"));
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task The_entries_a_case_gives_and_saves_stay_in_the_scratch_tenant_and_the_real_tenant_is_left_as_it_was()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, new Content
        {
            Id = Guid.NewGuid(), ContentType = "ticket", Data = new() { ["Title"] = "The tenant's own" },
        });
        var before = await host.CountsAsync(tenant);
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("gives-and-saves", GivenCase(
                [GivenEntry("a", "ticket", "One"), GivenEntry("b", "ticket", "Two")],
                new { entries = new object[] { new { @ref = "a", status = "Draft" }, new { @ref = "b", status = "Draft" } } })),
            ("updates", UpdateCase(new { Title = "Changed" }, new { entries = new[] { new { @ref = "t0", status = "Draft" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var after = await host.CountsAsync(tenant);
        var changed = after.Where(c => before.GetValueOrDefault(c.Key) != c.Value).ToDictionary(c => c.Key, c => c.Value - before.GetValueOrDefault(c.Key));
        changed.Should().BeEquivalentTo(new Dictionary<string, long> { [typeof(AuditEvent).FullName!] = 1 }, "the audit entry is the one thing written");
        var entries = await host.Callers.InTenantAsync(tenant, s => s.Query<Content>().ToListAsync(Ct));
        entries.Should().ContainSingle().Which.Data["Title"].Should().Be("The tenant's own");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_save_of_an_entry_the_case_gives_is_an_update_that_fires_the_updated_workflows_and_keeps_the_values_it_does_not_name()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var workflows = new Dictionary<string, object>
        {
            ["on-create"] = Workflow(Mail("ops@example.test", "Created")),
            ["on-update"] = new
            {
                triggerContentTypes = new[] { "ticket" },
                triggerEvents = new[] { "Updated" },
                actions = new[] { Mail("ops@example.test", "Updated", "Title is {{data.Title}}") },
            },
        };
        var expectsUpdated = (string text) => new
        {
            emails = new[] { new { subject = "Updated", bodyContains = text } },
            runs = new[] { new { workflow = "on-update", status = "Succeeded" } },
        };
        var document = Document(
            workflows,
            ("changes-a-value", UpdateCase(new { Title = "Changed" }, expectsUpdated("Title is Changed"))),
            ("keeps-the-given-value", UpdateCase(null, expectsUpdated("Title is Given"))));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "changes-a-value").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        CaseOf(body, "keeps-the-given-value").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        CaseOf(body, "changes-a-value").GetProperty("captured").GetProperty("emails").GetArrayLength()
            .Should().Be(1, "only the updated workflow ran: giving the entry fired the created one no more than the update did");
    }

    [Fact]
    public async Task A_save_the_checks_refuse_fails_the_case_and_says_why()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("refused", UpdateCase(new { Title = "Changed" }, new { none = new[] { "emails" } })));
        Rewrite(host, body => body.When!.Data = new() { ["Title"] = new Dictionary<string, object> { ["not"] = "a string" } });

        var (_, answer) = await PostAsync(client, document);

        var result = CaseOf(answer, "refused");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        var failure = FailureAt(result, "when");
        failure.Expected.Should().Be("the entry saved");
        failure.Actual.Should().StartWith("the save was refused");
        result.GetProperty("runs").GetArrayLength().Should().Be(0, "nothing was queued for an entry that was not saved");
    }

    [Fact]
    public async Task A_given_entry_the_checks_refuse_fails_the_case_at_that_entry_and_runs_no_event()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("refused", GivenCase([GivenEntry("t0", "ticket", "One"), GivenEntry("t9", "ticket", "Two")], new { none = new[] { "sms" } })));
        Rewrite(host, body => body.Given!.Entries![1]!.Data = new() { ["Title"] = new Dictionary<string, object> { ["not"] = "a string" } });

        var (response, answer) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, answer.ToString());
        var result = CaseOf(answer, "refused");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        var failure = FailureAt(result, "given.entries[1]");
        failure.Expected.Should().Be("the entry saved");
        failure.Actual.Should().StartWith("the save was refused");
        result.GetProperty("runs").GetArrayLength().Should().Be(0, "the event did not run");
        result.GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_case_that_gives_more_entries_than_the_setting_allows_is_refused_when_the_document_is_checked()
    {
        await using var host = NewHost(("Config:Tests:MaxEntriesPerCase", "2"));
        var (_, client) = await host.TenantAsync();
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("too-many", GivenCase([GivenEntry("a", "ticket", "1"), GivenEntry("b", "ticket", "2"), GivenEntry("c", "ticket", "3")], new { none = new[] { "sms" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should()
            .Contain(e => e!.Contains("given.entries") && e.Contains("at most 2"));
    }

    [Fact]
    public async Task A_case_whose_entries_pass_64_KiB_is_refused_when_the_document_is_checked()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var big = GivenEntry("a", "ticket", new string('x', 70 * 1024));
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("too-big", GivenCase([big], new { none = new[] { "sms" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body.ToString());
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("64 KiB"));
    }

    [Fact]
    public async Task The_run_holds_a_stored_case_to_the_count_bound_too_and_saves_none_of_its_entries()
    {
        await using var host = NewHost(("Config:Tests:MaxEntriesPerCase", "2"));
        var (_, client) = await host.TenantAsync();
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("stored-before-the-setting", GivenCase([GivenEntry("a", "ticket", "1")], new { none = new[] { "sms" } })));
        Rewrite(host, body => body.Given!.Entries =
        [
            new TestCaseEntry { Ref = "a", Type = "ticket", Data = new() { ["Title"] = "1" } },
            new TestCaseEntry { Ref = "b", Type = "ticket", Data = new() { ["Title"] = "2" } },
            new TestCaseEntry { Ref = "c", Type = "ticket", Data = new() { ["Title"] = "3" } },
        ]);
        var saved = Saved(host);

        var (_, answer) = await PostAsync(client, document);

        var result = CaseOf(answer, "stored-before-the-setting");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        var failure = FailureAt(result, "given.entries");
        (failure.Expected, failure.Actual).Should().Be(("at most 2 entries", "3 entries"));
        result.GetProperty("runs").GetArrayLength().Should().Be(0);
        saved.Should().ContainSingle().Which.Should().Be(0, "no entry was saved once the bound was passed");
    }

    [Fact]
    public async Task The_run_holds_a_stored_case_to_the_size_bound_too_and_saves_none_of_its_entries()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("stored-too-big", GivenCase([GivenEntry("a", "ticket", "1")], new { none = new[] { "sms" } })));
        Rewrite(host, body => body.Given!.Entries = [.. Enumerable.Range(0, 3).Select(i => new TestCaseEntry
        {
            Ref = $"e{i}", Type = "ticket", Data = new() { ["Title"] = new string('x', 30 * 1024) },
        })]);
        var saved = Saved(host);

        var (_, answer) = await PostAsync(client, document);

        var result = CaseOf(answer, "stored-too-big");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        FailureAt(result, "given.entries").Expected.Should().Be("at most 64 KiB");
        saved.Should().ContainSingle().Which.Should().Be(0, "no entry was saved once the bound was passed");
    }

    [Fact]
    public async Task The_entries_expectation_reads_what_a_workflow_changed_and_not_what_the_entry_was_saved_as()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Order());
        var workflows = new Dictionary<string, object>
        {
            ["pay-order"] = WorkflowFor("order", Step("Transition", new() { ["ContentType"] = "order", ["Transition"] = "Pay" })),
        };
        Dictionary<string, object> Saving(string state) => new()
        {
            ["when"] = new { @event = "save", entry = "o1", type = "order", data = new { Title = "A" } },
            ["expect"] = new { entries = new[] { new { @ref = "o1", state } } },
        };
        var document = Document(workflows, ("moved", Saving("Paid")), ("still-new", Saving("New")));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "moved").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var failure = FailureAt(CaseOf(body, "still-new"), "entries[0].state");
        (failure.Expected, failure.Actual).Should().Be(("New", "Paid"), "the workflow moved the entry after it was saved as New");
    }

    [Fact]
    public async Task A_save_of_a_given_entry_runs_the_type_s_save_rules_and_the_workflow_sees_what_they_wrote()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var type = ConfigCallers.Type("stamped", ("Title", "string"), ("Stamp", "string"));
        var rule = new RuleDefinition { Name = "stamp", All = [] };
        rule.Set["Stamp"] = "{{Title}}-ruled";
        type.Rules = [rule];
        await host.Callers.StoreInTenantAsync(tenant, type);
        var workflows = new Dictionary<string, object>
        {
            ["on-update"] = new
            {
                triggerContentTypes = new[] { "stamped" },
                triggerEvents = new[] { "Updated" },
                actions = new[] { Mail("ops@example.test", "Stamped", "Stamp is {{data.Stamp}}") },
            },
        };
        var given = new[] { GivenEntry("s0", "stamped", "Given") };
        var update = new Dictionary<string, object>
        {
            ["given"] = new { entries = given },
            ["when"] = new { @event = "save", entry = "s0", data = new { Title = "Changed" } },
            ["expect"] = new { emails = new[] { new { subject = "Stamped", bodyContains = "Stamp is Changed-ruled" } } },
        };

        var (response, body) = await PostAsync(client, Document(workflows, ("rules-run", update)));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "rules-run").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
    }

    [Fact]
    public async Task A_save_of_a_given_entry_the_before_save_checks_refuse_fails_the_case_at_when_and_runs_no_workflow()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var header = ConfigCallers.Type("invoice", ("Title", "string"), ("Total", "decimal"));
        header.Lines = new LinesDefinition { ContentType = "invoice-line", ParentField = "Invoice", TotalField = "Total", LineAmountField = "Amount" };
        var line = ConfigCallers.Type("invoice-line", ("Invoice", "reference"), ("Amount", "decimal"));
        line.Fields.Single(f => f.Name == "Invoice").ReferenceType = "invoice";
        await host.Callers.StoreInTenantAsync(tenant, header, line);
        var workflows = new Dictionary<string, object>
        {
            ["on-update"] = new
            {
                triggerContentTypes = new[] { "invoice" },
                triggerEvents = new[] { "Updated" },
                actions = new[] { Mail("ops@example.test", "Updated") },
            },
        };
        var given = new Dictionary<string, object>
        {
            ["ref"] = "i0", ["type"] = "invoice", ["data"] = new Dictionary<string, object> { ["Title"] = "Given", ["Total"] = 0 },
        };
        var update = new Dictionary<string, object>
        {
            ["given"] = new { entries = new[] { given } },
            ["when"] = new { @event = "save", entry = "i0", data = new { Total = 5 } },
            ["expect"] = new { none = new[] { "sms" } },
        };

        var (response, body) = await PostAsync(client, Document(workflows, ("totals", update)));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "totals");
        result.GetProperty("passed").GetBoolean().Should().BeFalse(body.ToString());
        var failure = FailureAt(result, "when");
        failure.Expected.Should().Be("the entry saved");
        failure.Actual.Should().Contain("add up", "the line totals check refused the update, with its own words");
        result.GetProperty("runs").GetArrayLength().Should().Be(0);
    }

    [Theory]
    [InlineData("status", "99", "is not a status")]
    [InlineData("status", "Nonsense", "is not a status")]
    [InlineData("state", "Shipped", "is not a lifecycle state of 'order'")]
    [InlineData("ref", "o1", "used twice")]
    public async Task A_stored_case_the_plan_never_saw_is_held_to_the_plan_s_rules_for_a_given_entry(string field, string value, string why)
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Order());
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Ticket")) },
            ("imported", GivenCase([GivenEntry("o1", "order", "A"), GivenEntry("o2", "order", "B")], new { none = new[] { "sms" } })));
        Rewrite(host, body =>
        {
            var entry = body.Given!.Entries![field == "ref" ? 1 : 0]!;
            switch (field)
            {
                case "status": entry.Status = value; break;
                case "state": entry.State = value; break;
                default: entry.Ref = value; break;
            }
        });
        var saved = Saved(host);

        var (_, answer) = await PostAsync(client, document);

        var result = CaseOf(answer, "imported");
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        var failure = FailureAt(result, field == "ref" ? "given.entries[1]" : "given.entries[0]");
        failure.Actual.Should().Contain(why);
        result.GetProperty("runs").GetArrayLength().Should().Be(0, "the event did not run");
        saved.Should().ContainSingle();
    }
}
