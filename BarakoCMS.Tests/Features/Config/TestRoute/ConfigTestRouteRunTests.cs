using System.Net;
using System.Text.Json;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// How a run treats what its cases make and break: a failed run fails its case, each case starts from the same state,
/// nothing is cut without a count, a stopped run ends cleanly, and a fault is not the caller's bad request.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, as the other route tests are. The class makes scratch tenants and holds the
/// deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteRunTests
{
    private const string Flow = "ticket-notify";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteRunTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static Dictionary<string, object> Flows(params object[] actions) => new() { [Flow] = Workflow(actions) };

    private static object None(params string[] kinds) => new { none = kinds };

    private static IEnumerable<string?> Texts(JsonElement list) => list.EnumerateArray().Select(e => e.GetString());

    private static JsonElement Failure(JsonElement result, string path) =>
        result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path);

    /// <summary>An <c>invoice</c> type that numbers its <c>Number</c> field, a workflow that mails the number, and one case for each title.</summary>
    private static Dictionary<string, object> Numbered(string strategy, params (string Key, string Title)[] cases)
    {
        var workflows = new Dictionary<string, object>
        {
            ["invoice-mail"] = WorkflowFor("invoice", Mail("ops@example.test", "Invoice", "{{data.Title}} {{data.Number}}")),
        };
        var document = Document(
            workflows,
            [.. cases.Select(c => (c.Key, (object)CaseFor("invoice", c.Title, new { emails = new[] { new { bodyContains = $"{c.Title} INV-0001" } } })))]);
        document["contentTypes"] = new Dictionary<string, object>
        {
            ["invoice"] = new
            {
                displayName = "Invoice",
                fields = new[]
                {
                    new { name = "Title", displayName = "Title", type = "string" },
                    new { name = "Number", displayName = "Number", type = "string" },
                },
            },
        };
        document["numbering"] = new Dictionary<string, object>
        {
            ["invoice"] = new { field = "Number", prefix = "INV-", padding = 4, reset = "Never", strategy },
        };
        return document;
    }

    [Fact]
    public async Task A_run_that_ends_failed_fails_a_case_that_expects_none_and_names_the_workflow_the_step_and_the_reason()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Step(FailAction.Name)),
            ("sends-nothing", Case(None("emails"))),
            ("names-the-failure", Case(new { none = new[] { "emails" }, runs = new[] { new { workflow = Flow, status = "Failed" } } })),
            ("names-another-status", Case(new { none = new[] { "emails" }, runs = new[] { new { workflow = Flow, status = "PartiallyFailed" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var unnamed = CaseOf(body, "sends-nothing");
        unnamed.GetProperty("passed").GetBoolean().Should().BeFalse("its workflow broke before it sent anything");
        var failure = unnamed.GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be($"failed.{Flow}");
        failure.GetProperty("actual").GetString().Should().Contain($"Failed: step 1 ({FailAction.Name}) Failed: {FailAction.Reason}")
            .And.NotContain("holds no");
        CaseOf(body, "names-the-failure").GetProperty("passed").GetBoolean().Should().BeTrue("the case says the run is to fail");
        var another = CaseOf(body, "names-another-status");
        another.GetProperty("passed").GetBoolean().Should().BeFalse("it names the workflow, but not the status the run ended in");
        another.GetProperty("failures").EnumerateArray().Select(f => f.GetProperty("expect").GetString())
            .Should().BeEquivalentTo([$"failed.{Flow}", "runs[0].status"]);
    }

    [Fact]
    public async Task A_step_that_fails_because_the_test_tenant_lacks_a_request_or_a_template_says_so()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var flows = new Dictionary<string, object>
        {
            ["needs-request"] = Workflow(Step("Request", new() { ["Request"] = "no-such-request" })),
            ["needs-template"] = Workflow(new
            {
                type = "Email",
                parameters = new Dictionary<string, string> { ["To"] = "ops@example.test", ["Subject"] = "S", ["Body"] = "B", ["Template"] = "welcome" },
            }),
        };

        var (response, body) = await PostAsync(client, Document(flows, ("sends-nothing", Case(None("emails")))));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "sends-nothing");
        Failure(result, "failed.needs-request").GetProperty("actual").GetString()
            .Should().Contain("No request definition with the slug 'no-such-request'").And.Contain("The test tenant holds no requests");
        Failure(result, "failed.needs-template").GetProperty("actual").GetString()
            .Should().Contain("No email template 'welcome'").And.Contain("The test tenant holds no email templates");
    }

    [Fact]
    public async Task What_a_case_made_is_removed_before_the_next_case_starts()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var seen = new List<(string Key, long Entries, long Runs, long Counters)>();
        host.Runner.AfterCase = async (scope, key, token) =>
        {
            var session = scope.Services.GetRequiredService<IDocumentSession>();
            var counters = (await session.QueryAsync<long>(
                $"select count(*) from {session.DocumentStore.Options.DatabaseSchemaName}.barako_number_counters where tenant_id = ?", token, session.TenantId)).Single();
            seen.Add((key, await session.Query<barakoCMS.Models.Content>().CountAsync(token), await session.Query<WorkflowRun>().CountAsync(token), counters));
        };

        var (response, body) = await PostAsync(client, Numbered("Sequence", ("case-a", "A"), ("case-b", "B")));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        seen.Select(s => s.Key).Should().Equal("case-a", "case-b");
        seen.Should().OnlyContain(s => s.Entries == 0 && s.Runs == 0 && s.Counters == 0, "each case starts from the configuration alone");
    }

    [Theory]
    [InlineData("Gapless")]
    [InlineData("Sequence")]
    [InlineData("HiLo")]
    public async Task Two_cases_that_take_a_number_get_the_same_number_in_either_order_and_alone(string strategy)
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var (_, forward) = await PostAsync(client, Numbered(strategy, ("case-a", "A"), ("case-b", "B")));
        var (_, backward) = await PostAsync(client, Numbered(strategy, ("case-a", "B"), ("case-b", "A")));
        var (_, alone) = await PostAsync(client, Numbered(strategy, ("case-a", "A"), ("case-b", "B")), only: ["case-b"]);

        forward.GetProperty("passed").GetBoolean().Should().BeTrue(forward.ToString());
        backward.GetProperty("passed").GetBoolean().Should().BeTrue(backward.ToString());
        alone.GetProperty("passed").GetBoolean().Should().BeTrue(alone.ToString());
    }

    [Fact]
    public async Task Twenty_steps_of_a_run_are_listed_and_a_21st_is_counted()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        Dictionary<string, object> flows = new()
        {
            ["flow-20"] = Workflow([.. Enumerable.Range(0, 20).Select(i => Mail("ops@example.test", $"Mail {i}"))]),
            ["flow-21"] = Workflow([.. Enumerable.Range(0, 21).Select(i => Mail("ops@example.test", $"Mail {i}"))]),
        };

        var (response, body) = await PostAsync(client, Document(flows, ("many-steps", Case(None("sms")))));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var runs = CaseOf(body, "many-steps").GetProperty("runs").EnumerateArray().ToList();
        var twenty = runs.Single(r => r.GetProperty("workflow").GetString() == "flow-20");
        twenty.GetProperty("actions").GetArrayLength().Should().Be(20);
        twenty.TryGetProperty("stepsOmitted", out _).Should().BeFalse("nothing was left out");
        var twentyOne = runs.Single(r => r.GetProperty("workflow").GetString() == "flow-21");
        twentyOne.GetProperty("actions").GetArrayLength().Should().Be(20);
        twentyOne.GetProperty("stepsOmitted").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Fifty_runs_are_listed_and_a_51st_is_counted()
    {
        await using var host = NewHost(("Config:Tests:MaxActionsPerCase", "100"));
        var (_, client) = await host.TenantAsync();
        var flows = Enumerable.Range(0, 51).ToDictionary(i => $"wf-{i:00}", i => Workflow(Mail("ops@example.test", $"Mail {i}")));

        var (response, body) = await PostAsync(client, Document(flows, ("many-runs", Case(None("sms")))));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "many-runs");
        result.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        result.GetProperty("runs").GetArrayLength().Should().Be(50);
        result.GetProperty("runsOmitted").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_case_that_sends_more_than_the_capture_keeps_fails_and_says_so()
    {
        await using var host = NewHost(("Config:Tests:MaxActionsPerCase", "500"));
        var (_, client) = await host.TenantAsync();
        var actions = Enumerable.Range(0, 101).Select(i => Mail("ops@example.test", $"Mail {i}")).ToArray();

        var (response, body) = await PostAsync(client, Document(Flows(actions), ("floods", Case(None("sms")))));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "floods");
        result.GetProperty("truncated").GetBoolean().Should().BeTrue();
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        Failure(result, "capture").GetProperty("actual").GetString().Should().Contain("dropped");
    }

    [Fact]
    public async Task Twenty_refusals_are_listed_and_the_rest_are_counted()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("real-case", Case(None("emails"))));
        var broken = Enumerable.Range(0, 21).ToDictionary(i => $"wf-{i:00}", i => Workflow(Step("Nope")));

        var (twenty, twentyBody) = await PostAsync(client, document, only: [.. Enumerable.Range(0, 20).Select(i => $"missing-{i:00}")]);
        var (twentyOne, twentyOneBody) = await PostAsync(client, document, only: [.. Enumerable.Range(0, 21).Select(i => $"missing-{i:00}")]);
        var (applied, appliedBody) = await PostAsync(client, Document(broken, ("real-case", Case(None("emails")))));

        twenty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        twentyBody.GetProperty("errors").GetArrayLength().Should().Be(20);
        twentyBody.TryGetProperty("errorsOmitted", out _).Should().BeFalse("nothing was left out");
        twentyOne.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        twentyOneBody.GetProperty("errors").GetArrayLength().Should().Be(20);
        twentyOneBody.GetProperty("errorsOmitted").GetInt32().Should().Be(1);
        applied.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        appliedBody.GetProperty("errors").GetArrayLength().Should().Be(20);
        appliedBody.GetProperty("errorsOmitted").GetInt32().Should().BeGreaterThan(0, "21 workflows each have a type that is not there");
    }

    [Fact]
    public async Task A_save_the_checks_refuse_fails_the_case_with_the_reason_the_checks_gave()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(null, ("saves-nothing", new Dictionary<string, object>
        {
            ["when"] = new { @event = "save", entry = "e1", type = "strict", data = new { } },
            ["expect"] = None("emails"),
        }));
        document["contentTypes"] = new Dictionary<string, object>
        {
            ["strict"] = new
            {
                displayName = "Strict",
                fields = new[] { new { name = "Title", displayName = "Title", type = "string", isRequired = true } },
            },
        };

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var failure = Failure(CaseOf(body, "saves-nothing"), "when");
        failure.GetProperty("actual").GetString().Should().Contain("the save was refused").And.Contain("is required");
    }

    [Fact]
    public async Task Credentials_in_a_text_message_and_in_what_a_failure_quotes_are_masked()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Step("SMS", new() { ["To"] = "+15550001", ["Message"] = "Code at https://app.example.test/c?token=SECRETSMS111&x=1" })),
            ("masked", Case(new { emails = new[] { new { subject = "Authorization: Bearer SECRETFAIL333xyz" } } })));

        var (_, body) = await PostAsync(client, document);

        var result = CaseOf(body, "masked");
        var sent = result.GetProperty("captured").GetProperty("sms").EnumerateArray().Should().ContainSingle().Subject;
        sent.GetProperty("message").GetString().Should().Contain("Code at").And.NotContain("SECRETSMS111");
        result.GetProperty("passed").GetBoolean().Should().BeFalse("no email was sent");
        body.ToString().Should().NotContain("SECRETFAIL333xyz").And.NotContain("SECRETSMS111");
    }

    [Fact]
    public async Task A_test_run_does_not_flush_the_permission_cache_of_the_deployment()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var expiry = host.Host.Services.GetRequiredService<PermissionExpiry>();
        var options = new MemoryCacheEntryOptions();
        expiry.Register(options, Guid.NewGuid());
        var tokens = options.ExpirationTokens.ToList();

        var (response, body) = await PostAsync(client, Document(Flows(Mail("ops@example.test", "New ticket")), ("notifies", Case(None("sms")))));

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        tokens.Should().NotBeEmpty().And.OnlyContain(t => !t.HasChanged, "a scratch tenant has no user whose decision is cached");
        expiry.ExpireAll();
        tokens.Should().Contain(t => t.HasChanged, "the probe sees an invalidation when there is one");
    }

    [Fact]
    public async Task Sections_a_test_does_not_apply_and_what_it_does_not_copy_are_named_in_the_notes()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenant, [.. new[] { 1, 2 }.Select(_ => new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = "dup",
            TriggerContentTypes = ["ticket"],
            TriggerEvents = ["Created"],
            TriggerContentType = "ticket",
            TriggerEvent = "Created",
            Actions = [new WorkflowAction { Type = "Email", Parameters = new() { ["To"] = "stored@example.test", ["Subject"] = "Stored", ["Body"] = "x" } }],
        })]);
        var document = Document(null, ("quiet", Case(None("sms"))));
        document["permissionRules"] = new Dictionary<string, object>();
        document["siteSettings"] = new Dictionary<string, object>();

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var notes = Texts(body.GetProperty("notes")).ToList();
        notes.Should().Contain(n => n!.StartsWith("permissionRules:"), "a case runs as the system, so rules are not applied");
        notes.Should().Contain(n => n!.StartsWith("siteSettings:"), "the site settings are written for a signed-in caller");
        notes.Should().Contain(n => n!.Contains("module seeds"), "a workflow a module seeds is not copied");
        notes.Should().Contain(n => n!.StartsWith("workflows:") && n.Contains("2 workflows are named 'dup'"), "what the export could not carry is said");
    }

    [Fact]
    public async Task A_stopped_run_reports_the_case_it_was_in_and_the_ones_after_it_as_not_run_and_removes_the_tenant()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        var document = Document(
            Flows(Step(GateAction.Name)),
            ("a-held", Case(None("sms"))),
            ("b-after", Case(None("sms"))));
        document["contentTypes"] = new Dictionary<string, object> { ["ticket"] = TicketType() };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var run = host.Runner.RunAsync(tenant, null, JsonSerializer.SerializeToElement(document), null, stop.Token);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await stop.CancelAsync();
        var outcome = await run;

        outcome.Admission.Should().Be(ScratchAdmission.Admitted);
        var cases = outcome.Response!.Cases;
        cases.Select(c => c.Key).Should().Equal("a-held", "b-after");
        cases.Should().OnlyContain(c => c.NotRun && !c.Passed);
        cases[0].Reason.Should().Contain("before this case finished");
        cases[1].Reason.Should().Contain("before this case").And.NotContain("finished");
        outcome.Response.Passed.Should().BeFalse();
        outcome.Response.NotRun.Should().Be(2);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_client_that_goes_away_during_a_case_leaves_the_audit_entry_of_the_run_and_nothing_else()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var held = Document(Flows(Step(GateAction.Name)), ("held", Case(None("sms"))));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = PostAsync(client, held, token: cancel.Token);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => call);
        (await host.Probes.Finished.WaitAsync(TimeSpan.FromSeconds(60), Ct)).Should().BeTrue("the server finishes the request after its client has gone");

        failure.Should().BeAssignableTo<OperationCanceledException>();
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
        await using var session = _fixture.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var entry = (await session.Query<AuditEvent>().Where(a => a.TenantSlug == tenant && a.Action == "config.tested").ToListAsync(Ct))
            .Should().ContainSingle("the run happened, so its entry is kept").Subject;
        entry.Metadata!["ran"].ToString().Should().Be("0");
        entry.Metadata["notRun"].ToString().Should().Be("1");
    }

    [Fact]
    public async Task A_fault_of_the_server_while_the_configuration_is_applied_is_503_and_a_document_that_does_not_apply_is_400()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        host.Runner.BeforeOverlay = (_, _) => throw new InvalidOperationException("boom with the words the log may not repeat");

        var (fault, faultBody) = await PostAsync(client, Document(null, ("quiet", Case(None("emails")))));

        fault.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        faultBody.ToString().Should().Contain("failed while it applied").And.NotContain("boom").And.NotContain("the log may not repeat");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle("a fault ends the run as any other does").Subject);

        host.Runner.BeforeOverlay = null;
        var (bad, badBody) = await PostAsync(client, Document(Flows(Step("Nope")), ("quiet", Case(None("emails")))));

        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a workflow with a type that is not there is the document's fault");
        Texts(badBody.GetProperty("errors")).Should().Contain(e => e!.Contains("Unknown action type 'Nope'"));
    }

    [Fact]
    public async Task Blocks_of_numbers_are_dropped_for_a_scratch_tenant_and_refused_for_any_other()
    {
        await using var host = NewHost();
        var allocator = host.Host.Services.GetRequiredService<HiLoNumberAllocator>();

        allocator.Invoking(a => a.Forget(ScratchTenants.NewSlug())).Should().NotThrow();
        allocator.Invoking(a => a.Forget("acme")).Should().Throw<ArgumentException>();
        allocator.Invoking(a => a.Forget(Tenant.DefaultSlug)).Should().Throw<ArgumentException>();
    }
}
