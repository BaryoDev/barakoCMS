using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Http;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using static BarakoCMS.Tests.Features.Config.TestRoute.ConfigTestHost;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// A JsonException raised by server code while a config route runs is answered with a fixed sentence and logged, and one
/// raised by reading the caller's body is answered as it always was.
/// </summary>
/// <remarks>
/// The plan, apply and test routes share the one place that maps the exception. The class derives a host whose workflow
/// runner and scratch runs share the deployment's one place for a scratch tenant, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ConfigJsonFaultTests
{
    // ErrorOptions.ContentType with the charset SerializerOptions adds to a problem answer, as FastEndpoints 8.3.0 sends it.
    private const string ProblemContentType = "application/problem+json; charset=utf-8";

    private const string Marker = "marker text of a stored document the answer may not repeat";

    private readonly IntegrationTestFixture _fixture;

    public ConfigJsonFaultTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ConfigTestHost NewHost() =>
        new(_fixture, configure: services => services.AddScoped<IConfigProvider>(_ => new JsonFaultSection()));

    private static object DocumentFor(string route) => route == "test"
        ? Document(null, ("quiet", Case(new { none = new[] { "emails" } })))
        : new Dictionary<string, object>
        {
            ["version"] = 1,
            [JsonFaultSection.Name] = new Dictionary<string, object> { ["stored"] = new { } },
        };

    private static async Task<(HttpResponseMessage Response, string Text)> PostRawAsync(HttpClient client, string route, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/api/config/{route}", content, Ct);
        return (response, await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("apply")]
    [InlineData("test")]
    public async Task A_json_exception_from_a_section_is_answered_with_one_fixed_sentence_and_logged_once(string route)
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();

        var response = await client.PostAsJsonAsync($"/api/config/{route}", new { document = DocumentFor(route) }, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        response.Content.Headers.ContentType!.ToString().Should().Be(ProblemContentType);
        text.Should().NotContain(Marker);
        text.Should().NotContain("LineNumber").And.NotContain("JsonException").And.NotContain("Path");
        var errors = JsonDocument.Parse(text).RootElement.GetProperty("errors").EnumerateArray().ToList();
        errors.Should().ContainSingle();
        errors[0].GetProperty("reason").GetString().Should().Be(JsonFaultAnswer.Sentence);
        errors[0].GetProperty("name").GetString().Should().BeEquivalentTo("GeneralErrors", "the name FastEndpoints gives an error with no field");

        var logged = host.Logs.Lines.Where(l => l.Category == typeof(JsonFaultAnswer).FullName).ToList();
        logged.Should().ContainSingle("the fault is logged once");
        logged[0].Level.Should().Be(LogEventLevel.Error);
        logged[0].Message.Should().Contain(Marker, "an operator reads the reason in the log, the caller does not");
    }

    [Theory]
    [InlineData("plan")]
    [InlineData("apply")]
    [InlineData("test")]
    public async Task A_body_that_is_not_json_is_answered_as_it_was_and_is_not_logged_as_a_fault(string route)
    {
        await using var host = NewHost();
        var (_, client) = await host.TenantAsync();
        const string control = "control line written by the test through the application's logger";
        host.Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("ConfigJsonFaultTests").LogError(control);
        host.Logs.Lines.Should().Contain(l => l.Message == control, "the capture holds what the host logs, so its silence below means something");

        var (response, text) = await PostRawAsync(client, route, "}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        response.Content.Headers.ContentType!.ToString().Should().Be(ProblemContentType);
        var traceId = JsonDocument.Parse(text).RootElement.GetProperty("traceId").GetString()!;
        traceId.Should().NotBeEmpty();
        text.Replace(traceId, "TRACE", StringComparison.Ordinal).Should().Be(PinnedMalformedBody(route));
        host.Logs.Lines.Should().NotContain(l => l.Category == typeof(JsonFaultAnswer).FullName);
    }

    /// <summary>
    /// What these routes answer to a body of one closing brace, as a run of this branch wrote it. The answer before the
    /// mark is built and written by FastEndpoints with the same options as its own default answer, so it is master's too.
    /// </summary>
    private static string PinnedMalformedBody(string route)
    {
        const string reason = "'}' is an invalid start of a value. LineNumber: 0 | BytePositionInLine: 0.";
        return "{\"type\":\"https://www.rfc-editor.org/rfc/rfc7231#section-6.5.1\",\"title\":\"Bad Request\",\"status\":400,"
            + $"\"instance\":\"/api/config/{route}\",\"traceId\":\"TRACE\",\"detail\":\"{reason}\","
            + $"\"errors\":[{{\"name\":\"serializerErrors\",\"reason\":\"{reason}\"}}]}}";
    }

    /// <summary>A section the tenant stores whose plan fails reading a stored document, with text a caller may not see.</summary>
    private sealed class JsonFaultSection : IConfigProvider
    {
        public const string Name = "zzjsonfault";

        public string Section => Name;

        public int Order => 900;

        public string ReadCapability => barakoCMS.Models.SystemCapabilities.ManageConfig;

        public string WriteCapability => barakoCMS.Models.SystemCapabilities.ManageConfig;

        public Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult<ConfigSectionExport?>(new ConfigSectionExport
            {
                Documents = new Dictionary<string, JsonElement> { ["stored"] = JsonSerializer.SerializeToElement(new { }) },
            });

        public Task<ConfigSectionPlan> PlanAsync(
            IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken cancellationToken) =>
            throw new JsonException(Marker);

        public Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
