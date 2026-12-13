using System.Net;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// What a case expects of the texts and the requests its workflows would have sent: read from what the capture kept for the
/// case, matched in any order with the count held, and none of it sent.
/// </summary>
/// <remarks>
/// The host is derived from the fixture's, with counting doubles behind every sender. The class makes scratch tenants and
/// holds the deployment's one run, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigTestRouteMessagesTests
{
    private const string Flow = "ticket-notify";

    private const string Request = "notify-erp";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRouteMessagesTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private ConfigTestHost NewHost() => new(_fixture);

    private static object Text(string to, string message) => Step("SMS", new() { ["To"] = to, ["Message"] = message });

    private static Dictionary<string, object> Flows(params object[] actions) => new() { [Flow] = Workflow(actions) };

    private static (string Expected, string Actual) FailureAt(System.Text.Json.JsonElement result, string path)
    {
        var failure = result.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("expect").GetString() == path);
        return (failure.GetProperty("expected").GetString()!, failure.GetProperty("actual").GetString()!);
    }

    /// <summary>Puts a connector and a request definition in the scratch tenant, which the document cannot yet carry.</summary>
    private static void GiveRequest(ConfigTestHost host) =>
        host.Runner.AfterOverlay = async (scope, token) =>
        {
            var session = scope.Services.GetRequiredService<IDocumentSession>();
            session.Store(new Connector { Id = Guid.NewGuid(), Name = "Erp", Slug = "erp", BaseUrl = "https://egress.example", Auth = ConnectorAuth.None });
            session.Store(new RequestDefinition
            {
                Id = Guid.NewGuid(), Name = "Notify", Slug = Request, ConnectorSlug = "erp", Method = "POST", PathTemplate = "/notify", BodyTemplate = "notify-body", BodyContentType = "text/plain",
            });
            await session.SaveChangesAsync(token);
        };

    [Fact]
    public async Task Texts_a_case_expects_are_matched_by_number_and_message_in_any_order_and_none_is_sent()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "Mail"), Text("+15550001", "A ticket came in"), Text("+15550002", "Second text")),
            ("matches", Case(new { sms = new object[] { new { to = "+15550002" }, new { to = "+15550001", bodyContains = "ticket" } } })),
            ("wrong-number", Case(new { sms = new[] { new { to = "+15559999" }, new { to = "+15550002" } } })),
            ("wrong-text", Case(new { sms = new object[] { new { to = "+15550001", bodyContains = "nope" }, new { to = "+15550002" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        CaseOf(body, "matches").GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        CaseOf(body, "matches").GetProperty("captured").GetProperty("sms").GetArrayLength().Should().Be(2);
        FailureAt(CaseOf(body, "wrong-number"), "sms[0].to").Should().Be(("+15559999", "+15550001"));
        FailureAt(CaseOf(body, "wrong-text"), "sms[0].bodyContains").Should().Be(("nope", "A ticket came in"));
        body.GetProperty("notRun").GetInt32().Should().Be(0);
        host.Real.Total.Should().Be(0, "the texts stopped at the capture");
    }

    [Fact]
    public async Task An_extra_or_a_missing_text_fails_the_count_and_an_email_is_not_a_text()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        var document = Document(
            Flows(Mail("ops@example.test", "Mail"), Text("+15550001", "One"), Text("+15550002", "Two")),
            ("too-few-listed", Case(new { sms = new[] { new { to = "+15550001" } } })),
            ("too-many-listed", Case(new { sms = new[] { new { to = "+15550001" }, new { to = "+15550002" }, new { to = "+15550003" } } })));

        var (_, body) = await PostAsync(client, document);

        FailureAt(CaseOf(body, "too-few-listed"), "sms").Should().Be(("1 sms", "2 sms"), "the email is not counted");
        var missing = CaseOf(body, "too-many-listed");
        FailureAt(missing, "sms").Should().Be(("3 sms", "2 sms"));
        FailureAt(missing, "sms[2]").Actual.Should().Be("no sms left to match");
    }

    [Fact]
    public async Task Requests_a_case_expects_are_matched_by_request_method_and_body_and_nothing_is_sent()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        GiveRequest(host);
        var given = new { responses = new Dictionary<string, object> { [Request] = new { status = 200, body = "{}" } } };
        var document = Document(
            Flows(Step("Request", new() { ["Request"] = Request })),
            ("matches", Case(new { requests = new[] { new { request = Request, method = "post", bodyContains = "notify-body" } } }, given)),
            ("wrong-method", Case(new { requests = new[] { new { request = Request, method = "GET" } } }, given)),
            ("wrong-request", Case(new { requests = new[] { new { request = "other-request" } } }, given)),
            ("wrong-body", Case(new { requests = new[] { new { request = Request, bodyContains = "absent" } } }, given)));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var matches = CaseOf(body, "matches");
        matches.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        matches.GetProperty("captured").GetProperty("requests").GetArrayLength().Should().Be(1);
        FailureAt(CaseOf(body, "wrong-method"), "requests[0].method").Should().Be(("GET", "POST"));
        FailureAt(CaseOf(body, "wrong-request"), "requests[0].request").Should().Be(("other-request", Request));
        FailureAt(CaseOf(body, "wrong-body"), "requests[0].bodyContains").Should().Be(("absent", "notify-body"));
        host.Real.Total.Should().Be(0, "the request stopped at the capture");
    }

    [Fact]
    public async Task A_request_is_counted_and_a_text_or_an_email_is_not_one()
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        GiveRequest(host);
        var document = Document(
            Flows(Mail("ops@example.test", "Mail"), Text("+15550001", "One"), Step("Request", new() { ["Request"] = Request })),
            ("two-listed", Case(new { requests = new[] { new { request = Request }, new { request = Request } } })));

        var (_, body) = await PostAsync(client, document);

        var result = CaseOf(body, "two-listed");
        FailureAt(result, "requests").Should().Be(("2 requests", "1 request"));
        FailureAt(result, "requests[1]").Actual.Should().Be("no request left to match");
    }
}
