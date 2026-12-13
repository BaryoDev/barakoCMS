using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// Who may run a test, when the route is off, what it refuses and how far a run may go, and that a scratch tenant is
/// removed however the run ends.
/// </summary>
/// <remarks>
/// One run at a time is the rule being proved in places, and the deployment's ledger is shared, so the class is on the
/// serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteRulesTests
{
    private const string Flow = "ticket-notify";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteRulesTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static Dictionary<string, object> Flows(params object[] actions) => new() { [Flow] = Workflow(actions) };

    private static Dictionary<string, object> Quiet(string key = "quiet") => Document(null, (key, Case(new { none = new[] { "emails" } })));

    private async Task<HttpClient> HoldingAsync(ConfigTestHost host, string tenant, params string[] capabilities)
    {
        var role = await host.Callers.RoleAsync(capabilities);
        return await host.Callers.ClientAsync(tenant, [role], host: host.Host);
    }

    [Fact]
    public async Task A_disabled_route_answers_404_and_the_other_config_routes_are_as_they_were()
    {
        await using var host = NewHost(("Config:Tests:Enabled", "false"));
        var (_, client) = await host.TenantAsync();

        var (test, _) = await PostAsync(client, Quiet());
        var notAnObject = await client.PostAsJsonAsync("/api/config/test", new { document = "nope" }, Ct);
        var notJson = await client.PostAsync("/api/config/test", new StringContent("this is not json", System.Text.Encoding.UTF8, "application/json"), Ct);
        var (plan, _) = await ConfigCallers.PlanAsync(client, new { version = 1 });
        var (export, _) = await ConfigCallers.ExportAsync(client);

        test.StatusCode.Should().Be(HttpStatusCode.NotFound);
        notAnObject.StatusCode.Should().Be(HttpStatusCode.NotFound, "a route that is off answers 404 before the body is judged");
        notJson.StatusCode.Should().Be(HttpStatusCode.NotFound, "and before the body is read, so a body that is not JSON gets the same answer");
        plan.StatusCode.Should().Be(HttpStatusCode.OK);
        export.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Slugs.Should().BeEmpty("a disabled route makes no scratch tenant");
    }

    [Fact]
    public async Task With_nothing_set_the_route_is_on_and_the_same_call_runs()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var (response, body) = await PostAsync(client, Quiet());

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
    }

    [Fact]
    public async Task A_caller_without_run_workflows_is_refused_and_one_who_holds_it_runs()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        var without = await HoldingAsync(host, tenant, SystemCapabilities.ManageConfig, SystemCapabilities.ManageContentTypes);
        var with = await HoldingAsync(host, tenant, SystemCapabilities.ManageConfig, SystemCapabilities.ManageContentTypes, SystemCapabilities.RunWorkflows);

        var (refused, refusedBody) = await PostAsync(without, Quiet());

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refusedBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().Contain(r => r!.Contains("run_workflows"));
        host.Slugs.Should().BeEmpty("a refused call makes no scratch tenant");

        var (allowed, allowedBody) = await PostAsync(with, Quiet());

        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        allowedBody.GetProperty("notes").EnumerateArray().Select(n => n.GetString())
            .Should().Contain(n => n!.StartsWith("workflows:") && n.Contains("cannot read"), "a section the caller cannot read is left out and said so");
    }

    [Fact]
    public async Task A_section_of_the_document_needs_the_capability_a_plan_of_it_needs()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        var basics = new[] { SystemCapabilities.ManageConfig, SystemCapabilities.ManageContentTypes, SystemCapabilities.RunWorkflows };
        var without = await HoldingAsync(host, tenant, basics);
        var with = await HoldingAsync(host, tenant, [.. basics, SystemCapabilities.ManageWorkflows]);
        var document = Document(Flows(Mail("ops@example.test", "New ticket")), ("notifies", Case(new { none = new[] { "sms" } })));

        var (refused, refusedBody) = await PostAsync(without, document);
        var (allowed, allowedBody) = await PostAsync(with, document);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refusedBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString())
            .Should().Contain(r => r!.Contains("workflows") && r.Contains(SystemCapabilities.ManageWorkflows));
        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
    }

    [Fact]
    public async Task A_tenant_admin_tests_its_own_configuration_and_a_type_of_another_tenant_is_not_there()
    {
        await using var host = NewHost();
        var (_, clientA) = await host.TenantAsync();
        var (tenantB, clientB) = await host.TenantAsync();
        await host.Callers.StoreInTenantAsync(tenantB, ConfigCallers.Type("only-in-b", ("Title", "string")));
        var forB = new Dictionary<string, object>
        {
            ["when"] = new { @event = "save", entry = "t1", type = "only-in-b" },
            ["expect"] = new { none = new[] { "emails" } },
        };
        string? realTenant = null;
        host.Runner.AfterOverlay = async (scope, _) =>
            realTenant = (await ScratchSeed.LedgerRowsAsync(_fixture.Services.GetRequiredService<IDocumentStore>(), scope.Slug, Ct)).Single().RealTenant;

        var (fromA, bodyFromA) = await PostAsync(clientA, Document(null, ("b-type", forB)));
        var (fromB, bodyFromB) = await PostAsync(clientB, Document(null, ("b-type", forB)));

        fromA.StatusCode.Should().Be(HttpStatusCode.BadRequest, "tenant A has no only-in-b type");
        bodyFromA.ToString().Should().Contain("only-in-b");
        fromB.StatusCode.Should().Be(HttpStatusCode.OK, bodyFromB.ToString());
        realTenant.Should().Be(tenantB, "the run is for the tenant of the caller whose case it ran");
    }

    [Fact]
    public async Task A_document_that_is_not_one_or_names_a_section_nobody_has_is_400_and_runs_nothing()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var notAnObject = await client.PostAsJsonAsync("/api/config/test", new { document = "nope" }, Ct);
        var (unknown, unknownBody) = await PostAsync(client, new { version = 1, nothing = new { } });
        var (badOnly, _) = await PostAsync(client, Quiet(), only: ["Not A Key"]);

        notAnObject.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknownBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("nothing"));
        badOnly.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        host.Slugs.Should().BeEmpty();
    }

    /// <summary>
    /// Bodies a plan refuses whole: not JSON, a document that is not an object, no version, a section that is not an
    /// object, a section this server does not know.
    /// </summary>
    [Theory]
    [InlineData("this is not json")]
    [InlineData("{\"document\":\"nope\"}")]
    [InlineData("{\"document\":[]}")]
    [InlineData("{\"document\":{\"contentTypes\":{}}}")]
    [InlineData("{\"document\":{\"version\":1,\"contentTypes\":5}}")]
    [InlineData("{\"document\":{\"version\":1,\"nothing\":{}}}")]
    public async Task A_body_a_plan_refuses_whole_is_the_same_400_with_the_same_errors_and_makes_no_scratch_tenant(string body)
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var plan = await client.PostAsync("/api/config/plan", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);
        var test = await client.PostAsync("/api/config/test", new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);
        var planErrors = JsonDocument.Parse(await plan.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("errors");

        plan.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        test.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        planErrors.GetArrayLength().Should().BeGreaterThan(0);
        JsonDocument.Parse(await test.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("errors").GetRawText()
            .Should().Be(planErrors.GetRawText(), "the test route reads the document as a plan does and says the same");
        host.Slugs.Should().BeEmpty();
    }

    /// <summary>
    /// A document a plan reports section errors for: a value of the wrong type, and a step type that is not there. Both calls
    /// go to one host, and the route cuts each line as it cuts every error, so the unknown step's list of types is cut alike.
    /// </summary>
    [Theory]
    [InlineData("contentTypes", "{\"ticket\":{\"displayName\":\"ticket\",\"fields\":5}}")]
    [InlineData("workflows", "{\"ticket-notify\":{\"triggerContentTypes\":[\"ticket\"],\"triggerEvents\":[\"Created\"],\"actions\":[{\"type\":\"Nope\",\"parameters\":{}}]}}")]
    public async Task A_document_a_plan_reports_section_errors_for_is_400_with_each_error_led_by_its_section_and_runs_no_case(string section, string documents)
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Quiet();
        document[section] = JsonDocument.Parse(documents).RootElement.Clone();

        var (plan, planBody) = await ConfigCallers.PlanAsync(client, document);
        var (apply, _) = await ConfigCallers.ApplyAsync(client, document);
        var (test, testBody) = await PostAsync(client, document);

        plan.StatusCode.Should().Be(HttpStatusCode.OK, "a plan answers 200 and lists what would fail");
        var reported = planBody.GetProperty("sections").EnumerateArray()
            .Where(s => s.GetProperty("section").GetString() == section)
            .SelectMany(s => s.GetProperty("errors").EnumerateArray().Select(e => ConfigTestText.Clean($"{section}: {e.GetString()}", ConfigTestRunner.Shown)))
            .ToList();
        reported.Should().NotBeEmpty(planBody.ToString());
        apply.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an apply of the same document is refused");
        test.StatusCode.Should().Be(HttpStatusCode.BadRequest, testBody.ToString());
        testBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(reported);
        testBody.GetProperty("cases").GetArrayLength().Should().Be(0, "nothing ran");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_host_that_cannot_capture_everything_answers_503_in_words_that_name_no_service()
    {
        var callers = new ConfigCallers(_fixture);
        var tenant = await callers.TenantAsync();
        var client = await callers.SuperAdminAsync(tenant);

        var (response, body) = await PostAsync(client, Quiet());

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var text = body.ToString();
        text.Should().Contain("cannot run tests").And.NotContain("RecordingEmailService").And.NotContain("IEmailService");
    }

    [Fact]
    public async Task A_document_over_2_MiB_is_refused_before_anything_runs_and_one_under_it_is_not()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var padded = Quiet();
        padded["exportedAt"] = new string('a', 3 * 1024 * 1024);

        var (response, body) = await PostAsync(client, padded);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("2 MiB"));
        host.Slugs.Should().BeEmpty();
    }

    [Fact]
    public async Task More_cases_than_a_call_allows_is_400_until_only_names_few_enough_and_an_unknown_name_is_400()
    {
        await using var host = NewHost(("Config:Tests:MaxCasesPerRun", "2"));
        var (_, client) = await host.TenantAsync();
        var document = Document(null,
            ("case-a", Case(new { none = new[] { "emails" } })),
            ("case-b", Case(new { none = new[] { "emails" } })),
            ("case-c", Case(new { none = new[] { "emails" } })));

        var (all, allBody) = await PostAsync(client, document);
        var (two, twoBody) = await PostAsync(client, document, only: ["case-a", "case-c"]);
        var (unknown, unknownBody) = await PostAsync(client, document, only: ["case-z"]);

        all.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        allBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("3 cases"));
        two.StatusCode.Should().Be(HttpStatusCode.OK, twoBody.ToString());
        twoBody.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("key").GetString()).Should().Equal(["case-a", "case-c"], "only narrows the run");
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknownBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("case-z"));
        host.Slugs.Should().HaveCount(1, "only the call that ran made a scratch tenant, and the two that were refused made none");
    }

    [Fact]
    public async Task A_case_that_would_run_more_actions_than_the_cap_stops_there_and_does_not_pass()
    {
        await using var host = NewHost(("Config:Tests:MaxActionsPerCase", "2"));
        var (_, client) = await host.TenantAsync();
        var three = Document(
            Flows(Mail("ops@example.test", "One"), Mail("ops@example.test", "Two"), Mail("ops@example.test", "Three")),
            ("long", Case(new { none = new[] { "sms" } })));
        var one = Document(Flows(Mail("ops@example.test", "One")), ("short", Case(new { none = new[] { "sms" } })));

        var (_, capped) = await PostAsync(client, three);
        var (_, within) = await PostAsync(client, one);

        var result = CaseOf(capped, "long");
        result.GetProperty("truncated").GetBoolean().Should().BeTrue();
        result.GetProperty("passed").GetBoolean().Should().BeFalse();
        result.GetProperty("failures").EnumerateArray().Should().ContainSingle().Which.GetProperty("expect").GetString().Should().Be("drain");
        CaseOf(within, "short").GetProperty("passed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_case_that_runs_past_its_time_is_stopped_and_fails_and_the_tenant_is_removed()
    {
        await using var host = NewHost(("Config:Tests:CaseTimeoutSeconds", "1"));
        var (_, client) = await host.TenantAsync();
        var document = Document(Flows(Step(StallAction.Name)), ("stalls", Case(new { none = new[] { "sms" } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var failure = CaseOf(body, "stalls").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be("drain");
        failure.GetProperty("actual").GetString().Should().Contain("deadline");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_second_run_for_the_tenant_or_beyond_the_deployment_cap_answers_409_while_the_first_is_held_open()
    {
        await using var host = NewHost(("Config:Tests:MaxRunning", "1"));
        var (_, client) = await host.TenantAsync();
        var (_, otherClient) = await host.TenantAsync();
        var held = Document(Flows(Step(GateAction.Name)), ("held", Case(new { runs = new[] { new { workflow = Flow, status = "Succeeded" } } })));

        var first = PostAsync(client, held);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var (sameTenant, sameBody) = await PostAsync(client, Quiet());
        var (otherTenant, otherBody) = await PostAsync(otherClient, Quiet());
        host.Probes.Release.SetResult();
        var (firstResponse, firstBody) = await first;

        sameTenant.StatusCode.Should().Be(HttpStatusCode.Conflict);
        sameBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("this tenant"));
        otherTenant.StatusCode.Should().Be(HttpStatusCode.Conflict);
        otherBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("as many tests"));
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK, firstBody.ToString());
        firstBody.GetProperty("passed").GetBoolean().Should().BeTrue(firstBody.ToString());
        var (again, _) = await PostAsync(client, Quiet());
        again.StatusCode.Should().Be(HttpStatusCode.OK, "the place is free again once the first run ends");
    }

    [Fact]
    public async Task A_run_refused_because_the_ledger_is_full_of_stuck_rows_is_409_and_says_the_earlier_runs_are_not_cleaned_up()
    {
        // The options are built when the services are registered, before a test's in-memory settings are read, so they are set here.
        const int batch = 2;
        await using var host = new ConfigTestHost(_fixture, null, services =>
        {
            services.RemoveAll<ScratchOptions>();
            services.AddSingleton(new ScratchOptions(1, TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(60), batch));
        });
        host.Host.Services.GetRequiredService<ScratchOptions>().JanitorBatch.Should().Be(batch);
        var (_, client) = await host.TenantAsync();
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        var stuck = new List<string>();
        try
        {
            for (var i = 0; i < batch; i++)
            {
                var row = await ScratchSeed.LedgerAsync(
                    store, ScratchTenants.NewSlug(), $"real-{Guid.NewGuid():N}"[..16], DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Cleaning, Ct, failedPasses: 99);
                stuck.Add(row.Slug);
            }

            var (response, body) = await PostAsync(client, Quiet());

            response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
            var errors = body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToList();
            errors.Should().Contain(e => e!.Contains("not cleaned up"));
            errors.Should().NotContain(e => e!.Contains("as many tests"), "retrying does not help, so it does not say try again shortly");
            host.Slugs.Should().BeEmpty("a refused run makes no scratch tenant");
        }
        finally
        {
            await ScratchSeed.ForgetAsync(store, stuck);
        }
    }

    [Fact]
    public async Task A_call_refused_for_its_cases_is_400_while_the_place_is_taken_and_takes_no_place_of_its_own()
    {
        await using var host = NewHost(("Config:Tests:MaxRunning", "1"), ("Config:Tests:MaxCasesPerRun", "1"));
        var (_, client) = await host.TenantAsync();
        var held = Document(Flows(Step(GateAction.Name)), ("held", Case(new { runs = new[] { new { workflow = Flow, status = "Succeeded" } } })));
        var two = Document(null, ("case-a", Case(new { none = new[] { "emails" } })), ("case-b", Case(new { none = new[] { "emails" } })));

        var first = PostAsync(client, held);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var (tooMany, tooManyBody) = await PostAsync(client, two);
        var (unknown, unknownBody) = await PostAsync(client, held, only: ["nothing-here"]);
        host.Probes.Release.SetResult();
        var (firstResponse, firstBody) = await first;

        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the cases are judged before a place is asked for, so the taken place is not what answers");
        tooManyBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("2 cases"));
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknownBody.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).Should().Contain(e => e!.Contains("nothing-here"));
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK, firstBody.ToString());
        host.Slugs.Should().ContainSingle("only the held run made a scratch tenant");
    }

    [Fact]
    public async Task A_run_that_throws_leaves_nothing_behind()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        host.Runner.AfterOverlay = (_, _) => throw new InvalidOperationException("boom");

        HttpStatusCode? status = null;
        var failure = await Record.ExceptionAsync(async () => status = (await PostAsync(client, Quiet())).Response.StatusCode);

        var slug = await host.FirstEnded.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await host.AssertRemovedAsync(slug);
        (failure is not null || status == HttpStatusCode.InternalServerError).Should().BeTrue("the call did not end as a success");
    }

    [Fact]
    public async Task A_request_cancelled_while_the_run_is_open_leaves_nothing_behind()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Runner.AfterOverlay = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var call = PostAsync(client, Quiet(), token: cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await cancel.CancelAsync();
        var failure = await Record.ExceptionAsync(() => call);

        var slug = await host.FirstEnded.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await host.AssertRemovedAsync(slug);
        failure.Should().BeAssignableTo<OperationCanceledException>();
    }
}
