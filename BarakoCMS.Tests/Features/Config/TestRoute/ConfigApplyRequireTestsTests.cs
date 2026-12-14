using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Config.Packages;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using static BarakoCMS.Tests.Features.Config.Packages.PackageCalls;
using static BarakoCMS.Tests.Features.Config.Packages.PackageUpgradeCalls;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// An apply or a package install that requires the test cases (#1205): with <c>requireTests</c> or
/// <c>Config:Tests:RequireOnApply</c> the cases run first, a case that fails or does not run stops the call with nothing
/// written, and with neither the call is what it always was.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender, and the class makes scratch tenants
/// that share the deployment's one place for them, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigApplyRequireTestsTests
{
    private const string Flow = "ticket-notify";

    private const string ApplyRoute = "/api/config/apply";

    private readonly IntegrationTestFixture _fixture;

    public ConfigApplyRequireTestsTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost(params (string Key, string Value)[] settings) =>
        new(_fixture, settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static Dictionary<string, object> Flows() => new() { [Flow] = Workflow(Mail("ops@example.test", "Right")) };

    /// <summary>A document whose one case expects the subject the workflow sends, so it passes when <paramref name="subject"/> is "Right".</summary>
    private static Dictionary<string, object> Cases(string subject, string key = "sends-mail") =>
        Document(Flows(), (key, Case(new { emails = new[] { new { to = "ops@example.test", subject } } })));

    private static Dictionary<string, object> Passing() => Cases("Right");

    private static Dictionary<string, object> Failing() => Cases("Wrong");

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> ApplyAsync(
        HttpClient client, object document, bool? requireTests = null, bool allowDestructive = false)
    {
        var body = new Dictionary<string, object?> { ["document"] = document, ["allowDestructive"] = allowDestructive };
        if (requireTests is { } flag)
        {
            body["requireTests"] = flag;
        }

        return await ReadAsync(await client.PostAsJsonAsync(ApplyRoute, body, Ct));
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : JsonDocument.Parse("{}").RootElement);
    }

    private Task<int> WorkflowsAsync(ConfigTestHost host, string tenant) =>
        host.Callers.InTenantAsync(tenant, s => s.Query<WorkflowDefinition>().CountAsync(Ct));

    private Task<int> CasesAsync(ConfigTestHost host, string tenant) =>
        host.Callers.InTenantAsync(tenant, s => s.Query<ConfigTestCase>().CountAsync(Ct));

    private async Task<List<AuditEvent>> AuditAsync(ConfigTestHost host, string tenant, string action) =>
        [.. (await host.Callers.InTenantAsync(null, s => s.Query<AuditEvent>().Where(e => e.TenantSlug == tenant && e.Action == action).ToListAsync(Ct)))!];

    private static string[] Errors(JsonElement body) =>
        [.. body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!)];

    private async Task AssertNothingWrittenAsync(ConfigTestHost host, string tenant)
    {
        (await WorkflowsAsync(host, tenant)).Should().Be(0, "a refused apply writes no workflow");
        (await CasesAsync(host, tenant)).Should().Be(0, "a refused apply stores no case");
    }

    [Fact]
    public async Task With_no_flag_and_the_setting_off_a_failing_case_does_not_stop_the_apply_and_no_case_runs()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();

        var (response, body) = await ApplyAsync(client, Failing());

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeTrue();
        body.TryGetProperty("tests", out _).Should().BeFalse("an apply that did not require the cases is written as it always was");
        host.Slugs.Should().BeEmpty("no scratch tenant is made when the cases are not required");
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
        (await CasesAsync(host, tenant)).Should().Be(1);
        (await AuditAsync(host, tenant, "config.tested")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_call_that_requires_the_cases_and_has_one_that_fails_answers_409_with_the_cases_and_writes_nothing()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();

        var (response, body) = await ApplyAsync(client, Failing(), requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeFalse();
        Errors(body).Should().ContainSingle().Which.Should().Contain("1 of the test cases failed").And.Contain("nothing was applied");
        var tests = body.GetProperty("tests");
        tests.GetProperty("passed").GetBoolean().Should().BeFalse();
        tests.GetProperty("failed").GetInt32().Should().Be(1);
        var failure = CaseOf(tests, "sends-mail").GetProperty("failures").EnumerateArray().Should().ContainSingle().Subject;
        failure.GetProperty("expect").GetString().Should().Be("emails[0].subject");
        body.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("section").GetString())
            .Should().Contain("workflows", "the answer carries the plan the cases ran against");
        await AssertNothingWrittenAsync(host, tenant);
        host.Real.Total.Should().Be(0, "nothing a case sends leaves the server");
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task A_refused_apply_is_in_the_audit_log_with_why_and_so_is_the_run_of_the_cases()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();

        await ApplyAsync(client, Failing(), requireTests: true);

        var refused = (await AuditAsync(host, tenant, "config.refused")).Should().ContainSingle().Subject;
        refused.Metadata["requireTests"].ToString().Should().Be("failed");
        refused.Metadata["status"].ToString().Should().Be("409");
        (await AuditAsync(host, tenant, "config.tested")).Should().ContainSingle("the run of the cases writes the entry the route writes");
    }

    [Fact]
    public async Task A_call_that_requires_the_cases_and_has_only_passing_ones_applies_and_answers_what_ran()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();

        var (response, body) = await ApplyAsync(client, Passing(), requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("applied").GetBoolean().Should().BeTrue();
        var tests = body.GetProperty("tests");
        tests.GetProperty("passed").GetBoolean().Should().BeTrue();
        tests.GetProperty("ran").GetInt32().Should().Be(1);
        CaseOf(tests, "sends-mail").GetProperty("passed").GetBoolean().Should().BeTrue();
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
        (await CasesAsync(host, tenant)).Should().Be(1);
        await host.AssertRemovedAsync(host.Slugs.Should().ContainSingle().Subject);
    }

    [Fact]
    public async Task The_setting_requires_the_cases_when_the_call_does_not_say()
    {
        await using var host = NewHost(("Config:Tests:RequireOnApply", "true"));
        var (tenant, client) = await host.TenantAsync();

        var (response, body) = await ApplyAsync(client, Failing());

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("tests").GetProperty("failed").GetInt32().Should().Be(1);
        await AssertNothingWrittenAsync(host, tenant);

        var (passed, passedBody) = await ApplyAsync(client, Passing());

        passed.StatusCode.Should().Be(HttpStatusCode.OK, passedBody.ToString());
        passedBody.GetProperty("tests").GetProperty("passed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_call_that_sends_requireTests_false_is_not_held_to_the_cases_whatever_the_setting_says()
    {
        await using var host = NewHost(("Config:Tests:RequireOnApply", "true"));
        var (tenant, client) = await host.TenantAsync();

        var (response, body) = await ApplyAsync(client, Failing(), requireTests: false);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty();
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
    }

    [Fact]
    public async Task A_case_that_does_not_run_stops_the_apply_as_a_failed_one_does()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var document = Document(null, ("ghost", Case(new { queries = new[] { new { query = "ghost-query", rows = 0 } } })));

        var (response, body) = await ApplyAsync(client, document, requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Errors(body).Should().ContainSingle().Which.Should().Contain("1 did not run");
        CaseOf(body.GetProperty("tests"), "ghost").GetProperty("notRun").GetBoolean().Should().BeTrue();
        (await CasesAsync(host, tenant)).Should().Be(0);
    }

    [Fact]
    public async Task With_no_case_at_all_a_required_apply_goes_through_and_says_so()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var document = new Dictionary<string, object> { ["version"] = 1, ["workflows"] = Flows() };

        var (response, body) = await ApplyAsync(client, document, requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var tests = body.GetProperty("tests");
        tests.GetProperty("passed").GetBoolean().Should().BeTrue();
        tests.GetProperty("ran").GetInt32().Should().Be(0);
        tests.GetProperty("notes").EnumerateArray().Select(n => n.GetString()).Should().Contain("There are no test cases to run.");
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
        host.Slugs.Should().BeEmpty("with nothing to run no scratch tenant is made and no place is taken");
        (await AuditAsync(host, tenant, "config.tested")).Should().BeEmpty("no run started");
    }

    [Fact]
    public async Task With_no_case_at_all_a_required_apply_is_not_refused_while_a_run_holds_the_place()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var held = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Step(GateAction.Name)) },
            ("held", Case(new { runs = new[] { new { workflow = Flow, status = "Succeeded" } } })));
        var empty = Document(new Dictionary<string, object> { ["other-flow"] = Workflow(Mail("ops@example.test", "Right")) });
        var (_, otherClient) = await host.TenantAsync();

        var first = PostAsync(client, held);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var (sameTenant, sameBody) = await ApplyAsync(client, empty, requireTests: true);
        var (otherTenant, otherBody) = await ApplyAsync(otherClient, empty, requireTests: true);
        host.Probes.Release.SetResult();
        await first;

        sameTenant.StatusCode.Should().Be(HttpStatusCode.OK, "a tenant with no case has nothing to wait for. " + sameBody);
        otherTenant.StatusCode.Should().Be(HttpStatusCode.OK, otherBody.ToString());
        sameBody.GetProperty("tests").GetProperty("passed").GetBoolean().Should().BeTrue();
        host.Slugs.Should().HaveCount(1, "only the held run made a scratch tenant");
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
    }

    [Fact]
    public async Task A_required_apply_that_has_cases_and_no_call_left_in_the_minute_answers_429_and_one_with_no_case_does_not_count()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        for (var i = 0; i < RateLimitSetup.ConfigTest.PermitLimit; i++)
        {
            var (ran, ranBody) = await PostAsync(client, Document(null));
            ran.StatusCode.Should().Be(HttpStatusCode.OK, ranBody.ToString());
        }

        var (response, body) = await ApplyAsync(client, Passing(), requireTests: true);
        var (routeRefused, _) = await PostAsync(client, Document(null));
        var (empty, emptyBody) = await ApplyAsync(client, new Dictionary<string, object> { ["version"] = 1 }, requireTests: true);
        var (plain, plainBody) = await ApplyAsync(client, Passing(), requireTests: false);

        routeRefused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the control: the route's calls are used up");
        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "an apply that runs cases is counted in the route's bucket. " + body);
        Errors(body).Should().Contain(e => e.Contains("Too many calls"));
        response.Headers.RetryAfter.Should().NotBeNull("the 429 of an apply says when to come back, as the route's does");
        response.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(RateLimitSetup.ConfigTest.WindowSeconds));
        (await WorkflowsAsync(host, tenant)).Should().Be(1, "only the apply that did not require the cases wrote");
        empty.StatusCode.Should().Be(HttpStatusCode.OK, "an apply with no case to run costs nothing and is not counted. " + emptyBody);
        plain.StatusCode.Should().Be(HttpStatusCode.OK, plainBody.ToString());
        (await AuditAsync(host, tenant, "config.refused")).Should().ContainSingle(a => a.Metadata["status"].ToString() == "429");
    }

    [Fact]
    public async Task A_call_the_route_has_counted_and_one_an_apply_has_counted_share_one_bucket()
    {
        var quota = new ConfigTestQuota();
        var passed = 0;
        var middleware = new RateLimitAfterAuthentication(
            _ => { passed++; return Task.CompletedTask; },
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Moq.Mock.Of<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(l => l.ApplicationStopped == CancellationToken.None),
            quota);
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(RateLimitAfterAuthentication.UserClaim, Guid.NewGuid().ToString())], "test"));
        var route = new Microsoft.AspNetCore.Http.Endpoint(
            _ => Task.CompletedTask,
            new Microsoft.AspNetCore.Http.EndpointMetadataCollection(new Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute(RateLimitSetup.ConfigTestPolicy)),
            "config-test");
        for (var i = 0; i < RateLimitSetup.ConfigTest.PermitLimit; i++)
        {
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = user };
            context.Response.Body = new MemoryStream();
            context.SetEndpoint(route);
            await middleware.InvokeAsync(context);
        }

        using var lease = await quota.AcquireAsync(user, Ct);

        passed.Should().Be(RateLimitSetup.ConfigTest.PermitLimit, "the control: the route's calls were let through");
        lease.IsAcquired.Should().BeFalse("the calls the route counted are the calls an apply has");
        quota.Dispose();
    }

    [Fact]
    public async Task A_document_over_2_MiB_is_refused_before_any_case_runs_when_the_cases_are_required_and_not_otherwise()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var padded = Passing();
        padded["exportedAt"] = new string('a', 3 * 1024 * 1024);

        var (response, body) = await ApplyAsync(client, padded, requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Errors(body).Should().Contain(e => e.Contains("2 MiB")).And.Contain(e => e.Contains("nothing was applied"));
        host.Slugs.Should().BeEmpty("no scratch tenant is made for a document the route would refuse");
        await AssertNothingWrittenAsync(host, tenant);
        (await AuditAsync(host, tenant, "config.refused")).Should().ContainSingle().Which.Metadata["requireTests"].ToString().Should().Be("not-run");

        var (waived, waivedBody) = await ApplyAsync(client, padded, requireTests: false);

        waived.StatusCode.Should().Be(HttpStatusCode.OK, waivedBody.ToString());
    }

    [Fact]
    public async Task A_document_over_2_MiB_with_no_case_to_run_is_not_refused_for_its_size()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var padded = new Dictionary<string, object> { ["version"] = 1, ["workflows"] = Flows(), ["exportedAt"] = new string('a', 3 * 1024 * 1024) };

        var (response, body) = await ApplyAsync(client, padded, requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("tests").GetProperty("ran").GetInt32().Should().Be(0);
        host.Slugs.Should().BeEmpty();
        (await WorkflowsAsync(host, tenant)).Should().Be(1);
    }

    [Fact]
    public async Task A_caller_who_may_read_a_section_and_not_write_it_gets_the_403_of_the_apply_and_no_case_runs()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        var role = await host.Callers.RoleAsync(SystemCapabilities.ManageConfig, SystemCapabilities.RunWorkflows, SystemCapabilities.ViewConnectors);
        var client = await host.Callers.ClientAsync(tenant, [role], host: host.Host);
        var document = Document(null, ("sends-mail", Case(new { emails = new[] { new { to = "ops@example.test", subject = "Wrong" } } })));
        document["connectors"] = new Dictionary<string, object> { ["crm"] = ConnectorDoc("https://crm.example.com") };

        var (plain, plainBody) = await ApplyAsync(client, document);
        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);

        plain.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the control: the apply asks for the write capability. " + plainBody);
        required.StatusCode.Should().Be(HttpStatusCode.Forbidden, requiredBody.ToString());
        requiredBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().Contain(r => r!.Contains("manage_connectors"));
        requiredBody.TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty("a call the apply refuses runs no case");
    }

    [Fact]
    public async Task A_document_the_apply_would_refuse_anyway_answers_as_it_always_has_and_runs_no_case()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var document = Failing();
        document["no-such-section"] = new Dictionary<string, object>();

        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);
        var (plain, plainBody) = await ApplyAsync(client, document);

        plain.StatusCode.Should().Be(HttpStatusCode.BadRequest, plainBody.ToString());
        required.StatusCode.Should().Be(plain.StatusCode, "a document the apply refuses is answered by the apply");
        requiredBody.TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty("no case ran for a document that does not apply");
        await AssertNothingWrittenAsync(host, tenant);
    }

    [Fact]
    public async Task A_section_the_apply_would_refuse_answers_as_it_always_has_and_runs_no_case()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var document = Failing();
        document["numbering"] = new Dictionary<string, object> { ["no-such-type"] = NumberDoc("Q-") };

        var (plain, plainBody) = await ApplyAsync(client, document);
        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);

        plain.StatusCode.Should().Be(HttpStatusCode.BadRequest, plainBody.ToString());
        required.StatusCode.Should().Be(HttpStatusCode.BadRequest, requiredBody.ToString());
        requiredBody.TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty("no case ran for a section that does not apply");
        await AssertNothingWrittenAsync(host, tenant);
    }

    [Fact]
    public async Task More_cases_than_a_call_runs_stop_a_required_apply_with_409_and_do_not_stop_one_that_does_not_require_them()
    {
        await using var host = NewHost(("Config:Tests:MaxCasesPerRun", "1"));
        var (tenant, client) = await host.TenantAsync();
        var document = Document(
            Flows(),
            ("first-case", Case(new { emails = new[] { new { to = "ops@example.test", subject = "Right" } } })),
            ("second-case", Case(new { emails = new[] { new { to = "ops@example.test", subject = "Right" } } })));

        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);

        required.StatusCode.Should().Be(HttpStatusCode.Conflict, requiredBody.ToString());
        Errors(requiredBody).Should().Contain(e => e.Contains("could not run")).And.Contain(e => e.Contains("2 cases is more than one call runs"));
        Errors(requiredBody).Should().Contain(e => e.Contains("Config:Tests:MaxCasesPerRun") && e.Contains("requireTests as false"))
            .And.NotContain(e => e.Contains(" in only"), "an apply has no only to name cases in");
        host.Slugs.Should().BeEmpty("a call refused for its cases makes no scratch tenant");
        await AssertNothingWrittenAsync(host, tenant);
        (await AuditAsync(host, tenant, "config.refused")).Should().ContainSingle().Which.Metadata["requireTests"].ToString().Should().Be("not-run");

        var (plain, plainBody) = await ApplyAsync(client, document);

        plain.StatusCode.Should().Be(HttpStatusCode.OK, "the control: without the flag the cases are only stored. " + plainBody);
    }

    [Fact]
    public async Task A_destructive_change_that_is_not_allowed_answers_409_as_it_always_has_and_runs_no_case()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        (await ApplyAsync(client, Passing())).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the workflow is stored");
        var document = Document(new Dictionary<string, object>(), ("sends-mail", Case(new { none = new[] { "emails" } })));

        var (plain, plainBody) = await ApplyAsync(client, document);
        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);

        plain.StatusCode.Should().Be(HttpStatusCode.Conflict, "the control: dropping the workflow is destructive. " + plainBody);
        required.StatusCode.Should().Be(HttpStatusCode.Conflict, requiredBody.ToString());
        requiredBody.TryGetProperty("tests", out _).Should().BeFalse("the cases do not run for a change the apply refuses");
        host.Slugs.Should().BeEmpty();
        (await WorkflowsAsync(host, tenant)).Should().Be(1);

        var (allowed, allowedBody) = await ApplyAsync(client, document, requireTests: true, allowDestructive: true);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        allowedBody.GetProperty("tests").GetProperty("passed").GetBoolean().Should().BeTrue();
        (await WorkflowsAsync(host, tenant)).Should().Be(0);
    }

    [Fact]
    public async Task A_caller_without_run_workflows_is_refused_with_403_when_the_cases_are_required_and_not_when_they_are_not()
    {
        await using var host = NewHost();
        var (tenant, _) = await host.TenantAsync();
        var role = await host.Callers.RoleAsync(SystemCapabilities.ManageConfig);
        var client = await host.Callers.ClientAsync(tenant, [role], host: host.Host);
        var document = Document(null, ("quiet", Case(new { none = new[] { "emails" } })));

        var (required, requiredBody) = await ApplyAsync(client, document, requireTests: true);

        required.StatusCode.Should().Be(HttpStatusCode.Forbidden, requiredBody.ToString());
        requiredBody.GetProperty("refusals").EnumerateArray().Select(r => r.GetString()).Should().Contain(r => r!.Contains("run_workflows"));
        host.Slugs.Should().BeEmpty("a refused call makes no scratch tenant");
        (await CasesAsync(host, tenant)).Should().Be(0);

        var (plain, plainBody) = await ApplyAsync(client, document);

        plain.StatusCode.Should().Be(HttpStatusCode.OK, plainBody.ToString());
        (await CasesAsync(host, tenant)).Should().Be(1);
    }

    [Fact]
    public async Task A_required_apply_of_a_document_with_no_cases_runs_the_cases_the_tenant_stores()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        (await ApplyAsync(client, Failing())).Response.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the failing case is stored");
        var unrelated = Document(new Dictionary<string, object> { [Flow] = Workflow(Mail("ops@example.test", "Right")), ["other-flow"] = Workflow(Mail("ops@example.test", "Other")) });

        var (response, body) = await ApplyAsync(client, unrelated, requireTests: true);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        body.GetProperty("tests").GetProperty("failed").GetInt32().Should().Be(1);
        CaseOf(body.GetProperty("tests"), "sends-mail").GetProperty("passed").GetBoolean().Should().BeFalse();
        (await WorkflowsAsync(host, tenant)).Should().Be(1, "the second workflow was not written");
    }

    [Fact]
    public async Task A_required_apply_while_a_test_run_for_the_tenant_is_going_answers_the_same_409_as_the_route_and_writes_nothing()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var held = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Step(GateAction.Name)) },
            ("held", Case(new { runs = new[] { new { workflow = Flow, status = "Succeeded" } } })));

        var first = PostAsync(client, held);
        await host.Probes.Entered.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var (response, body) = await ApplyAsync(client, Passing(), requireTests: true);
        host.Probes.Release.SetResult();
        var (firstResponse, _) = await first;

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, body.ToString());
        Errors(body).Should().Contain(e => e.Contains("this tenant"), "a full place is refused as the route refuses it");
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        await AssertNothingWrittenAsync(host, tenant);
    }

    [Fact]
    public async Task A_server_that_has_the_test_route_off_refuses_a_call_that_requires_the_cases_and_goes_on_without_them_when_told_to()
    {
        await using var host = NewHost(("Config:Tests:Enabled", "false"), ("Config:Tests:RequireOnApply", "true"));
        var (tenant, client) = await host.TenantAsync();

        var (setting, settingBody) = await ApplyAsync(client, Passing());
        var (asked, askedBody) = await ApplyAsync(client, Passing(), requireTests: true);

        setting.StatusCode.Should().Be(HttpStatusCode.Conflict, settingBody.ToString());
        asked.StatusCode.Should().Be(HttpStatusCode.Conflict, askedBody.ToString());
        Errors(settingBody).Should().ContainSingle().Which.Should().Contain("Config:Tests:Enabled");
        await AssertNothingWrittenAsync(host, tenant);
        (await AuditAsync(host, tenant, "config.refused")).Should().HaveCount(2).And.OnlyContain(a => a.Metadata["requireTests"].ToString() == "off");

        var (waived, waivedBody) = await ApplyAsync(client, Passing(), requireTests: false);

        waived.StatusCode.Should().Be(HttpStatusCode.OK, waivedBody.ToString());
        host.Slugs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_plan_never_runs_the_cases_and_has_no_tests_in_its_answer()
    {
        await using var host = NewHost(("Config:Tests:RequireOnApply", "true"));
        var (_, client) = await host.TenantAsync();

        var (response, body) = await ConfigCallers.PlanAsync(client, Failing());

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        body.TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty();
    }

    private static Dictionary<string, object> Package(string version, Dictionary<string, object> body)
    {
        var document = Pack(version);
        foreach (var (section, value) in body.Where(s => s.Key != "version"))
        {
            document[section] = value;
        }

        return document;
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Body)> InstallAsync(
        HttpClient client, object document, bool? requireTests, object? upgrade = null)
    {
        var body = new Dictionary<string, object?> { ["document"] = document, ["expectHash"] = HashOf(document) };
        if (requireTests is { } flag)
        {
            body["requireTests"] = flag;
        }

        if (upgrade is not null)
        {
            body["upgrade"] = upgrade;
        }

        return await ReadAsync(await client.PostAsJsonAsync("/api/config/packages/install", body, Ct));
    }

    [Fact]
    public async Task A_package_that_carries_cases_is_installed_only_when_they_pass_if_the_install_requires_them()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var failing = Package("1.0.0", Failing());
        var passing = Package("1.0.0", Passing());

        var (_, other) = await host.TenantAsync();
        var (plain, plainBody) = await InstallAsync(other, failing, requireTests: null);
        plain.StatusCode.Should().Be(HttpStatusCode.OK, "without the flag the install is what it was: " + plainBody);
        plainBody.GetProperty("plan").TryGetProperty("tests", out _).Should().BeFalse();
        host.Slugs.Should().BeEmpty();

        var (refused, refusedBody) = await InstallAsync(client, failing, requireTests: true);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, refusedBody.ToString());
        var plan = refusedBody.GetProperty("plan");
        plan.GetProperty("applied").GetBoolean().Should().BeFalse();
        plan.GetProperty("tests").GetProperty("failed").GetInt32().Should().Be(1);
        (await InstalledAsync(client)).Should().BeNull("a package whose cases fail is not recorded");
        (await WorkflowsAsync(host, tenant)).Should().Be(0);

        var (allowed, allowedBody) = await InstallAsync(client, passing, requireTests: true);

        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        allowedBody.GetProperty("plan").GetProperty("tests").GetProperty("passed").GetBoolean().Should().BeTrue();
        (await InstalledAsync(client)).Should().NotBeNull();
    }

    [Fact]
    public async Task The_setting_holds_a_package_install_to_the_cases_and_a_plan_of_the_package_does_not_run_them()
    {
        await using var host = NewHost(("Config:Tests:RequireOnApply", "true"));
        var (_, client) = await host.TenantAsync();
        var failing = Package("1.0.0", Failing());

        var (planned, plannedBody) = await PackagePlanAsync(client, failing);
        var (refused, refusedBody) = await InstallAsync(client, failing, requireTests: null);

        planned.StatusCode.Should().Be(HttpStatusCode.OK, plannedBody.ToString());
        plannedBody.GetProperty("plan").TryGetProperty("tests", out _).Should().BeFalse();
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, refusedBody.ToString());
        (await InstalledAsync(client)).Should().BeNull();
    }

    [Fact]
    public async Task An_upgrade_that_carries_a_failing_case_is_refused_when_the_install_requires_the_cases_and_one_that_passes_is_installed()
    {
        await using var host = NewHost();
        var (tenant, client) = await host.TenantAsync();
        var role = TestNames.Compact("Desk ");
        var first = Pack("1.0.0", roles: new() { [role] = RoleDoc("first") });
        (await PlanThenInstallAsync(client, first)).Response.StatusCode.Should().Be(HttpStatusCode.OK);
        var failing = UpgradeTo(role, Failing());
        var token = TokenOf(await PlanUpgradeAsync(client, failing));

        var (refused, refusedBody) = await InstallAsync(client, failing, requireTests: true, upgrade: new { expectPlan = token });

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, refusedBody.ToString());
        refusedBody.GetProperty("plan").GetProperty("tests").GetProperty("failed").GetInt32().Should().Be(1);
        (await InstalledAsync(client))!.Value.GetProperty("version").GetString().Should().Be("1.0.0");
        (await WorkflowsAsync(host, tenant)).Should().Be(0);
        var row = (await AuditAsync(host, tenant, "config.refused")).Should().ContainSingle().Subject;
        row.Metadata["requireTests"].ToString().Should().Be("failed");
        row.Metadata["package"].ToString().Should().Be("upgrade-pack", "the refusal of an upgrade says which package it is for");
        row.Metadata["version"].ToString().Should().Be("1.1.0");

        var passing = UpgradeTo(role, Passing());
        var passingToken = TokenOf(await PlanUpgradeAsync(client, passing));
        var (allowed, allowedBody) = await InstallAsync(client, passing, requireTests: true, upgrade: new { expectPlan = passingToken });

        allowed.StatusCode.Should().Be(HttpStatusCode.OK, allowedBody.ToString());
        allowedBody.GetProperty("plan").GetProperty("tests").GetProperty("passed").GetBoolean().Should().BeTrue();
        (await InstalledAsync(client))!.Value.GetProperty("version").GetString().Should().Be("1.1.0");
    }

    /// <summary>Version 1.1.0 of the package of the upgrade test: the same role, and the workflow and cases of <paramref name="cases"/>.</summary>
    private static Dictionary<string, object> UpgradeTo(string role, Dictionary<string, object> cases)
    {
        var next = Package("1.1.0", cases);
        next["roles"] = new Dictionary<string, object> { [role] = RoleDoc("first") };
        return next;
    }
}
