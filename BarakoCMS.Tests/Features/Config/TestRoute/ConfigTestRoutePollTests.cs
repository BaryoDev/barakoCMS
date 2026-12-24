using System.Net;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// Issue #1203, slice 4b: a <c>Wait</c> that polls, run by a configuration test. The first poll is made when the step
/// opens, it is captured and not sent, and the case's canned answer decides the step.
/// </summary>
[Collection("IntegrationSerial")]
public class ConfigTestRoutePollTests
{
    private const string Flow = "ticket-notify";

    private const string Request = "job-status";

    private const string Token = "token-marker-1203";

    private readonly IntegrationTestFixture _fixture;

    public ConfigTestRoutePollTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static void GiveRequest(ConfigTestHost host) =>
        host.Runner.AfterOverlay = async (scope, token) =>
        {
            var session = scope.Services.GetRequiredService<IDocumentSession>();
            var connector = new Connector
            {
                Id = Guid.NewGuid(), Name = "Jobs", Slug = "jobs", BaseUrl = "https://egress.example",
                Auth = ConnectorAuth.BearerToken, SecretKeys = [ConnectorSecretKeys.Token],
            };
            session.Store(connector);
            session.Store(new ConnectorSecret
            {
                Id = Guid.NewGuid(),
                ConnectorId = connector.Id,
                Key = ConnectorSecretKeys.Token,
                ProtectedValue = scope.Services.GetRequiredService<IConnectorSecretProtector>().Protect(Token),
            });
            session.Store(new RequestDefinition
            {
                Id = Guid.NewGuid(), Name = "Status", Slug = Request, ConnectorSlug = "jobs", Method = "GET",
                PathTemplate = "/jobs/{{poll.job}}",
            });
            await session.SaveChangesAsync(token);
        };

    private static object Poll() => Step("Wait", new()
    {
        ["Until"] = "Poll", ["Request"] = Request, ["Job"] = "job-7", ["Interval"] = "5m", ["Status"] = "$.state",
        ["Done"] = "[\"done\"]", ["Failed"] = "[\"error\"]", ["Timeout"] = "1h",
    });

    [Theory]
    [InlineData("{\"state\":\"done\"}", "Succeeded")]
    [InlineData("{\"state\":\"error\"}", "Failed")]
    [InlineData("{\"state\":\"working\"}", "Parked")]
    [InlineData(null, "Parked")]
    public async Task A_poll_in_a_config_test_is_captured_and_not_sent_and_the_canned_answer_decides(
        string? answer, string status)
    {
        await using var host = new ConfigTestHost(_fixture);
        var (_, client) = await host.TenantAsync();
        GiveRequest(host);
        var given = answer is null
            ? null
            : new { responses = new Dictionary<string, object> { [Request] = new { status = 200, body = answer } } };
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(Poll()) },
            ("poll", Case(new
            {
                requests = new[] { new { request = Request, method = "GET" } },
                runs = new[] { new { workflow = Flow, status } },
            }, given)));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "poll");
        result.GetProperty("passed").GetBoolean().Should().BeTrue(body.ToString());
        var captured = result.GetProperty("captured").GetProperty("requests").GetRawText();
        captured.Should().Contain("/jobs/job-7").And.NotContain(Token);
        host.Real.Total.Should().Be(0, "the poll stopped at the capture");
    }

    // The test tenant is given no request, as in a real run, so the save there has no connector to judge Job by.
    [Fact]
    public async Task A_job_that_reads_a_guarded_field_does_not_stop_a_config_test_from_running()
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, client) = await host.TenantAsync();
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using (var session = store.LightweightSession(tenant))
        {
            var ticket = await session.Query<ContentTypeDefinition>()
                .FirstAsync(t => t.Name == "ticket", TestContext.Current.CancellationToken);
            ticket.Fields.Add(new FieldDefinition
            {
                Name = "Code", DisplayName = "Code", Type = "string", Sensitivity = SensitivityLevel.Sensitive,
            });
            session.Store(ticket);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var poll = Step("Wait", new()
        {
            ["Until"] = "Poll", ["Request"] = Request, ["Job"] = "{{Code}}", ["Interval"] = "5m", ["Status"] = "$.state",
            ["Done"] = "[\"done\"]", ["Failed"] = "[\"error\"]", ["Timeout"] = "1h",
        });
        var document = Document(
            new Dictionary<string, object> { [Flow] = Workflow(poll) },
            ("poll", Case(new { runs = new[] { new { workflow = Flow, status = "Failed" } } })));

        var (response, body) = await PostAsync(client, document);

        response.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());
        var result = CaseOf(body, "poll");
        result.GetProperty("notRun").GetBoolean().Should().BeTrue(body.ToString());
        result.GetProperty("reason").GetString().Should().Contain("No request definition with the slug");
        host.Real.Total.Should().Be(0);
    }
}
