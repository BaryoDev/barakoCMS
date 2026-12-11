using System.Net;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// What POST /api/config/test answers for a case: what passed, what failed and how the failure reads, what the run
/// would have sent, and that none of it left the process or touched the real tenant.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender. The class makes scratch tenants and
/// holds the deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteTests
{
    private const string Flow = "ticket-notify";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static Dictionary<string, object> Flows(params object[] actions) => new() { [Flow] = Workflow(actions) };

    [Fact]
    public async Task A_passing_case_reports_what_it_would_have_sent_and_nothing_real_is_sent_or_changed()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var before = await host.CountsAsync(tenant);
        var document = Document(
            Flows(
                Mail("ops@example.test", "New ticket"),
                Step("Sms", new() { ["To"] = "+15550001", ["Message"] = "A ticket came in" }),
                Step("Webhook", new() { ["Url"] = "https://hooks.example.test/in" })),
            ("notifies", Case(new
            {
                emails = new[] { new { to = "ops@example.test", subject = "New ticket" } },
                runs = new[] { new { workflow = Flow, status = "Succeeded" } },
            })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var captured = CaseOf(body, "notifies").GetProperty("captured");
        captured.GetProperty("emails").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("to").GetString().Should().Be("ops@example.test");
        captured.GetProperty("sms").GetArrayLength().Should().Be(1);
        captured.GetProperty("requests").GetArrayLength().Should().Be(1);
        host.Real.Total.Should().Be(0, "the email, the text and the request each stopped at the capture");

        var after = await host.CountsAsync(tenant);
        var changed = after.Where(c => before.GetValueOrDefault(c.Key) != c.Value).ToDictionary(c => c.Key, c => c.Value - before.GetValueOrDefault(c.Key));
        changed.Should().BeEquivalentTo(new Dictionary<string, long> { [typeof(AuditEvent).FullName!] = 1 }, "the audit entry is the one thing written");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task The_one_audit_entry_holds_counts_and_nothing_a_case_said()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("secret-recipient@example.test", "Secret subject")),
            ("quiet-case", Case(new { emails = new[] { new { to = "secret-recipient@example.test" } } })));

        await PostAsync(client, document);

        await using var session = _fixture.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var entries = await session.Query<AuditEvent>().Where(a => a.TenantSlug == tenant && a.Action == "config.tested").ToListAsync(Ct);
        var entry = entries.Should().ContainSingle().Subject;
        var text = JsonSerializer.Serialize(entry);
        text.Should().NotContain("quiet-case").And.NotContain("secret-recipient").And.NotContain("Secret subject");
        entry.Metadata.Should().ContainKey("cases").WhoseValue.ToString().Should().Be("1");
        entry.ActorUsername.Should().StartWith("cfg-");
    }

    [Fact]
    public async Task An_email_that_differs_fails_the_case_and_the_failure_names_the_path_what_was_expected_and_what_was_sent()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "Right subject")),
            ("wrong-subject", Case(new { emails = new[] { new { to = "ops@example.test", subject = "Wrong subject" } } })),
            ("right-subject", Case(new { emails = new[] { new { to = "ops@example.test", subject = "Right subject" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, "a failing case is a result, not an error");
        body.GetProperty("passed").GetBoolean().Should().BeFalse();
        CaseOf(body, "right-subject").GetProperty("passed").GetBoolean().Should().BeTrue();
        var failure = CaseOf(body, "wrong-subject").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be("emails[0].subject");
        failure.GetProperty("expected").GetString().Should().Be("Wrong subject");
        failure.GetProperty("actual").GetString().Should().Be("Right subject");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle("a failing case ends the run as any other does").Subject);
    }

    [Fact]
    public async Task An_extra_email_fails_the_count_and_a_missing_one_is_named()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "One"), Mail("ops@example.test", "Two")),
            ("too-many", Case(new { emails = new[] { new { subject = "One" } } })),
            ("both", Case(new { emails = new[] { new { subject = "Two" }, new { subject = "One" } } })),
            ("missing", Case(new { emails = new[] { new { subject = "One" }, new { subject = "Two" }, new { subject = "Three" } } })));

        var (_, body) = await PostAsync(client, document);

        var tooMany = CaseOf(body, "too-many").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        tooMany.GetProperty("expect").GetString().Should().Be("emails");
        tooMany.GetProperty("expected").GetString().Should().Be("1 email");
        tooMany.GetProperty("actual").GetString().Should().Be("2 emails");
        CaseOf(body, "both").GetProperty("passed").GetBoolean().Should().BeTrue("the order of the emails does not matter");
        CaseOf(body, "missing").GetProperty("failures").EnumerateArray().Select(f => f.GetProperty("expect").GetString())
            .Should().Contain("emails[2]");
    }

    [Fact]
    public async Task None_fails_for_the_kind_that_was_sent_and_not_for_another()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "New ticket")),
            ("no-emails", Case(new { none = new[] { "emails" } })),
            ("no-sms", Case(new { none = new[] { "sms" } })));

        var (_, body) = await PostAsync(client, document);

        var failure = CaseOf(body, "no-emails").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be("none.emails");
        failure.GetProperty("actual").GetString().Should().Be("1 sent");
        CaseOf(body, "no-sms").GetProperty("passed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_run_expectation_matches_the_workflow_and_its_status()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "New ticket")),
            ("succeeded", Case(new { runs = new[] { new { workflow = Flow, status = "Succeeded" } } })),
            ("failed", Case(new { runs = new[] { new { workflow = Flow, status = "Failed" } } })));

        var (_, body) = await PostAsync(client, document);

        CaseOf(body, "succeeded").GetProperty("passed").GetBoolean().Should().BeTrue();
        var failure = CaseOf(body, "failed").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be("runs[0].status");
        failure.GetProperty("actual").GetString().Should().Be("Succeeded");
    }

    [Fact]
    public async Task A_step_whose_action_is_not_safe_in_a_test_is_skipped_reported_and_fails_a_case_that_did_not_allow_it()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Step(UnsafeAction.Name)),
            ("unlisted", Case(new { runs = new[] { new { workflow = Flow } } })),
            ("listed", Case(new { runs = new[] { new { workflow = Flow } }, skipped = new[] { UnsafeAction.Name } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        host.Probes.UnsafeRuns.Should().Be(0, "the action never ran");
        var step = CaseOf(body, "listed").GetProperty("runs").EnumerateArray().Should().ContainSingle().Subject
            .GetProperty("actions").EnumerateArray().Should().ContainSingle().Subject;
        step.GetProperty("skippedInTest").GetBoolean().Should().BeTrue();
        CaseOf(body, "listed").GetProperty("passed").GetBoolean().Should().BeTrue();
        CaseOf(body, "unlisted").GetProperty("failures").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("expect").GetString().Should().Be($"skipped.{UnsafeAction.Name}");
    }

    [Fact]
    public async Task The_tenants_own_configuration_is_applied_and_a_section_of_the_candidate_replaces_it_without_touching_the_tenant()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = Flow,
            TriggerContentTypes = ["ticket"],
            TriggerEvents = ["Created"],
            TriggerContentType = "ticket",
            TriggerEvent = "Created",
            Actions = [new WorkflowAction { Type = "Email", Parameters = new() { ["To"] = "stored@example.test", ["Subject"] = "Stored", ["Body"] = "x" } }],
        });
        var toStored = Case(new { emails = new[] { new { to = "stored@example.test" } } });
        var toCandidate = Case(new { emails = new[] { new { to = "candidate@example.test" } } });

        var (_, kept) = await PostAsync(client, Document(null, ("uses-stored", toStored)));
        var (_, replaced) = await PostAsync(client, Document(Flows(Mail("candidate@example.test", "Candidate")), ("uses-candidate", toCandidate)));

        CaseOf(kept, "uses-stored").GetProperty("passed").GetBoolean().Should().BeTrue(kept.ToString());
        CaseOf(replaced, "uses-candidate").GetProperty("passed").GetBoolean().Should().BeTrue(replaced.ToString());
        var stored = await host.Callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().ToListAsync(Ct));
        stored.Should().ContainSingle().Which.Actions.Single().Parameters["To"].Should().Be("stored@example.test");
    }

    [Fact]
    public async Task A_section_a_test_does_not_apply_is_named_in_the_notes()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("quiet", Case(new { none = new[] { "emails" } })));
        document["roles"] = new Dictionary<string, object>();

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var notes = body.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        notes.Should().Contain(n => n.StartsWith("roles:"), "a case acts as the system, so roles are not applied");
        notes.Should().Contain(n => n.Contains("not copied"), "requests, entries, users and files stay behind");
    }

    [Fact]
    public async Task A_case_that_needs_a_kind_this_version_does_not_run_is_reported_not_run_with_the_kind_and_never_passed()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var withEntries = new Dictionary<string, object>
        {
            ["given"] = new { entries = new[] { new { @ref = "t0", type = "ticket" } } },
            ["when"] = new { @event = "save", entry = "t1", type = "ticket" },
            ["expect"] = new { none = new[] { "emails" } },
        };
        var document = Document(
            Flows(Mail("ops@example.test", "x")),
            ("needs-entries", withEntries),
            ("needs-sms", Case(new { sms = new[] { new { to = "+15550001" } } })),
            ("runs-fine", Case(new { emails = new[] { new { to = "ops@example.test" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("passed").GetBoolean().Should().BeFalse("a case that did not run does not pass");
        body.GetProperty("notRun").GetInt32().Should().Be(2);
        CaseOf(body, "needs-entries").GetProperty("reason").GetString().Should().Contain("given.entries");
        CaseOf(body, "needs-sms").GetProperty("reason").GetString().Should().Contain("expect.sms");
        CaseOf(body, "needs-entries").GetProperty("passed").GetBoolean().Should().BeFalse();
        CaseOf(body, "runs-fine").GetProperty("passed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Credentials_in_what_a_case_sent_are_masked_in_the_answer()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var body = "Reset at https://app.example.test/reset?token=SECRETTOKEN123&x=1 and Authorization: Bearer SECRETBEARER456xyz";
        var document = Document(
            Flows(Mail("ops@example.test", "Reset", body)),
            ("masked", Case(new { emails = new[] { new { to = "ops@example.test" } } })));

        var (_, answer) = await PostAsync(client, document);

        var sent = CaseOf(answer, "masked").GetProperty("captured").GetProperty("emails").EnumerateArray().Should().ContainSingle().Subject;
        sent.GetProperty("body").GetString().Should().Contain("Reset at").And.NotContain("SECRETTOKEN123").And.NotContain("SECRETBEARER456xyz");
    }

    [Fact]
    public async Task The_answer_lists_at_most_20_of_each_kind_and_says_how_many_it_left_out()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var actions = Enumerable.Range(0, 25).Select(i => Mail("ops@example.test", $"Mail {i}")).ToArray();
        var document = Document(Flows(actions), ("many", Case(new { none = new[] { "sms" } })));

        var (_, answer) = await PostAsync(client, document);

        var result = CaseOf(answer, "many");
        result.GetProperty("passed").GetBoolean().Should().BeTrue(answer.ToString());
        result.GetProperty("captured").GetProperty("emails").GetArrayLength().Should().Be(20);
        result.GetProperty("captured").GetProperty("omitted").GetInt32().Should().Be(5);
    }

    [Fact]
    public async Task A_tenant_with_no_cases_passes_with_a_note()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var (response, body) = await PostAsync(client, Document(null));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.GetProperty("passed").GetBoolean().Should().BeTrue();
        body.GetProperty("cases").GetArrayLength().Should().Be(0);
        body.GetProperty("notes").EnumerateArray().Select(n => n.GetString()).Should().Contain(n => n!.Contains("no test cases"));
    }
}
