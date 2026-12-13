using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The events a case can raise besides a save: a transition of an entry the case gives, and a sweep of the schedule
/// workflows as of a moment the case names. Each runs in the scratch tenant alone.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender. The class makes scratch tenants and
/// holds the deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteEventsTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteEventsTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost() => new(_fixture);

    /// <summary>An <c>order</c> type that moves from New to Paid by Pay, which asks for a Reference when it is told to.</summary>
    private static ContentTypeDefinition Order(bool takesReference = false)
    {
        var type = ConfigCallers.Type("order", ("Title", "string"), ("Reference", "string"));
        type.Lifecycle = new LifecycleDefinition
        {
            States = ["New", "Paid"],
            InitialState = "New",
            Transitions = [new StateTransition { Name = "Pay", From = "New", To = "Paid", RequiredFields = takesReference ? ["Reference"] : [] }],
        };
        return type;
    }

    /// <summary>A workflow section entry for entries of <paramref name="type"/> that runs these actions on <paramref name="trigger"/>.</summary>
    private static object On(string type, string trigger, params object[] actions) => new
    {
        triggerContentTypes = new[] { type },
        triggerEvents = new[] { trigger },
        actions,
    };

    private static object GivenOrder(string state) => new Dictionary<string, object>
    {
        ["ref"] = "o1",
        ["type"] = "order",
        ["state"] = state,
        ["data"] = new Dictionary<string, object> { ["Title"] = "First" },
    };

    private static Dictionary<string, object> Moving(object when, object expect, string state = "New") => new()
    {
        ["given"] = new { entries = new[] { GivenOrder(state) } },
        ["when"] = when,
        ["expect"] = expect,
    };

    private static object Pay(object? data = null) => data is null
        ? new { @event = "transition", entry = "o1", transition = "Pay" }
        : new { @event = "transition", entry = "o1", transition = "Pay", data };

    private static JsonElement FailureAt(JsonElement result, string path) =>
        result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path);

    [Fact]
    public async Task A_transition_a_case_makes_runs_the_workflows_of_that_transition_and_not_those_of_a_save()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Order());
        var workflows = new Dictionary<string, object>
        {
            ["on-pay"] = On("order", "transition:Pay", Mail("ops@example.test", "Paid")),
            ["on-update"] = On("order", "Updated", Step("SMS", new() { ["To"] = "+15550001", ["Message"] = "Edited" })),
        };
        var document = Document(
            workflows,
            ("pays", Moving(Pay(), new
            {
                emails = new[] { new { subject = "Paid" } },
                entries = new[] { new { @ref = "o1", state = "Paid" } },
                runs = new[] { new { workflow = "on-pay", status = "Succeeded" } },
                none = new[] { "sms" },
            })),
            ("wrong-state", Moving(Pay(), new { entries = new[] { new { @ref = "o1", state = "New" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var paid = CaseOf(body, "pays");
        paid.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        paid.GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(1);
        paid.GetProperty("captured").GetProperty("sms").GetArrayLength().Should().Be(0, "a transition is not a save, so the updated workflow did not run");
        var wrong = FailureAt(CaseOf(body, "wrong-state"), "entries[0].state");
        (wrong.GetProperty("expected").GetString(), wrong.GetProperty("actual").GetString()).Should().Be(("New", "Paid"));
        body.GetProperty("notRun").GetInt32().Should().Be(0);
        host.Real.Total.Should().Be(0, "nothing a transition sent left the capture");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_transition_sends_the_fields_it_takes_and_one_the_checks_refuse_fails_the_case_at_when()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Order(takesReference: true));
        var workflows = new Dictionary<string, object>
        {
            ["on-pay"] = On("order", "transition:Pay", Mail("ops@example.test", "Paid", "Reference {{data.Reference}}")),
            ["on-update"] = On("order", "Updated", Step("SMS", new() { ["To"] = "+15550001", ["Message"] = "Edited" })),
        };
        var document = Document(
            workflows,
            ("sends-reference", Moving(Pay(new { Reference = "R-77" }), new
            {
                emails = new[] { new { bodyContains = "Reference R-77" } },
                sms = new[] { new { to = "+15550001" } },
            })),
            ("leaves-it-out", Moving(Pay(), new { none = new[] { "emails", "sms" } })),
            ("moves-twice", Moving(Pay(new { Reference = "R-78" }), new { none = new[] { "emails", "sms" } }, state: "Paid")));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "sends-reference").GetProperty("passed").GetBoolean().Should().BeTrue(
            "the values a transition sends are an update of their own, so the workflow for an update ran as well: " + body);
        var missing = CaseOf(body, "leaves-it-out");
        missing.GetProperty("passed").GetBoolean().Should().BeFalse();
        FailureAt(missing, "when").GetProperty("actual").GetString().Should().Contain("Reference").And.Contain("required");
        missing.GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(0, "a refused transition queues no workflow");
        var twice = CaseOf(body, "moves-twice");
        twice.GetProperty("passed").GetBoolean().Should().BeFalse();
        FailureAt(twice, "when").GetProperty("actual").GetString().Should().Contain("Conflict").And.Contain("moves New to Paid");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    private static ContentTypeDefinition Appointment() => ConfigCallers.Type("appointment", ("StartsAt", "string"));

    /// <summary>A schedule workflow that mails a reminder a day before an appointment starts.</summary>
    private static object Reminder(string subject) => new
    {
        dateSchedule = new { contentType = "appointment", dateField = "StartsAt", offset = "-24h" },
        actions = new[] { Mail("ops@example.test", subject) },
    };

    private static object GivenAppointment() => new Dictionary<string, object>
    {
        ["ref"] = "a1",
        ["type"] = "appointment",
        ["data"] = new Dictionary<string, object> { ["StartsAt"] = "2026-12-10T09:00:00Z" },
    };

    private static Dictionary<string, object> Sweeping(string now, object expect) => new()
    {
        ["given"] = new { entries = new[] { GivenAppointment() } },
        ["when"] = new { @event = "schedule", now },
        ["expect"] = expect,
    };

    [Fact]
    public async Task A_schedule_event_queues_the_runs_due_at_the_time_the_case_names_and_no_others()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Appointment());
        var document = Document(
            new Dictionary<string, object> { ["remind"] = Reminder("Tomorrow") },
            ("due", Sweeping("2026-12-09T10:00:00Z", new
            {
                emails = new[] { new { subject = "Tomorrow" } },
                runs = new[] { new { workflow = "remind", status = "Succeeded" } },
            })),
            ("before", Sweeping("2026-12-08T00:00:00Z", new { none = new[] { "emails" } })),
            ("after-the-grace", Sweeping("2026-12-20T00:00:00Z", new { none = new[] { "emails" } })),
            ("expects-too-early", Sweeping("2026-12-08T00:00:00Z", new { emails = new[] { new { subject = "Tomorrow" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "due").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        CaseOf(body, "due").GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(1);
        CaseOf(body, "before").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        CaseOf(body, "before").GetProperty("runs").GetArrayLength().Should().Be(0, "the reminder is not due yet");
        CaseOf(body, "after-the-grace").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var early = CaseOf(body, "expects-too-early");
        early.GetProperty("passed").GetBoolean().Should().BeFalse();
        FailureAt(early, "emails").GetProperty("actual").GetString().Should().Be("0 emails");
        host.Real.Total.Should().Be(0);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_schedule_sweep_in_a_case_leaves_a_real_tenants_schedule_untouched()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, Appointment());
        var (applied, appliedBody) = await ConfigCallers.ApplyAsync(
            client, new { version = 1, workflows = new Dictionary<string, object> { ["real-remind"] = Reminder("The real reminder") } });
        applied.StatusCode.Should().Be(HttpStatusCode.OK, appliedBody.ToString());
        await host.Callers.StoreInTenantAsync(tenant, new Content
        {
            Id = Guid.NewGuid(), ContentType = "appointment", Data = new() { ["StartsAt"] = "2026-12-10T09:00:00Z" },
        });
        var before = await host.CountsAsync(tenant);
        var document = Document(
            new Dictionary<string, object> { ["scratch-remind"] = Reminder("The case reminder") },
            ("sweeps", Sweeping("2026-12-09T10:00:00Z", new { emails = new[] { new { subject = "The case reminder" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "sweeps");
        result.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        result.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("workflow").GetString())
            .Should().Equal(new[] { "scratch-remind" }, "the real tenant's own schedule workflow is not swept");
        host.Real.Total.Should().Be(0, "the real tenant's reminder sent nothing");
        var after = await host.CountsAsync(tenant);
        var changed = after.Where(c => before.GetValueOrDefault(c.Key) != c.Value).ToDictionary(c => c.Key, c => c.Value - before.GetValueOrDefault(c.Key));
        changed.Should().BeEquivalentTo(new Dictionary<string, long> { [typeof(AuditEvent).FullName!] = 1 }, "the audit entry is the one thing written");
        (await host.Callers.InTenantAsync(tenant, s => s.Query<WorkflowRun>().CountAsync(Ct))).Should().Be(0, "no run was queued for the real tenant");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }
}
