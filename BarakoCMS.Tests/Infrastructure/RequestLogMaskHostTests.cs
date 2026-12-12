using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests.Infrastructure;

/// <summary>
/// Real requests through the test host, with the hosting request line turned on and every event the host
/// logs captured with its properties: the text of a credential is in no captured line, and the masked path is.
/// </summary>
/// <remarks>
/// The hosting "Request starting" line is not written at the default level, so the host here is set to write it.
/// A control line logged through the same host is asserted to reach the capture first, so a capture that sees
/// nothing cannot pass. Only what a request leaves in this application's own log is judged: a proxy's access
/// log is the operator's.
/// </remarks>
[Collection("Integration2")]
public class RequestLogMaskHostTests : IAsyncLifetime
{
    private static readonly object HostGate = new();
    private static readonly Lines Captured = new();
    private static WebApplicationFactory<Program>? _host;
    private static int _ip;

    private readonly WebApplicationFactory<Program> _factory;

    public RequestLogMaskHostTests(IntegrationTestFixture fixture)
    {
        lock (HostGate)
        {
            _factory = _host ??= fixture.WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Serilog:MinimumLevel:Override:Microsoft.AspNetCore.Hosting.Diagnostics", "Information");
                builder.ConfigureServices(s =>
                {
                    s.AddSingleton<IStartupFilter, TestRemoteIpFilter>();
                    s.AddSingleton<ILogEventSink>(Captured);
                });
            });
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static string Secret() => "s" + Guid.NewGuid().ToString("N");

    private async Task<HttpStatusCode> GetAsync(string target)
    {
        var n = Interlocked.Increment(ref _ip);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"198.53.{100 + n / 250}.{1 + n % 250}");
        using var response = await client.GetAsync(target, Ct);
        return response.StatusCode;
    }

    private IReadOnlyList<string> LinesAfterControl()
    {
        var control = $"request log control {Guid.NewGuid():N}";
        _factory.Services.GetRequiredService<ILogger<RequestLogMaskHostTests>>().LogWarning("{Control}", control);

        var lines = Captured.All;
        lines.Should().Contain(l => l.Contains(control, StringComparison.Ordinal), "the capture sees what the host logs");
        return lines;
    }

    [Fact]
    public async Task A_deletion_status_code_is_in_no_logged_line_and_its_masked_path_is()
    {
        var code = Secret();

        await GetAsync($"/api/auth/facebook/data-deletion/status/{code}");

        var lines = LinesAfterControl();
        lines.Should().NotContain(l => l.Contains(code, StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains("/api/auth/facebook/data-deletion/status/{code}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_action_link_preview_token_is_in_no_logged_line_and_its_masked_path_is()
    {
        var token = Secret();

        await GetAsync($"/api/public/action-links/{token}");

        var lines = LinesAfterControl();
        lines.Should().NotContain(l => l.Contains(token, StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains("/api/public/action-links/{token}", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/api/auth/magic-link/confirm?token={0}", "token={secret}")]
    [InlineData("/api/auth/magic-link/confirm?access_token={0}", "access_token={secret}")]
    public async Task A_credential_in_the_query_is_in_no_logged_line_and_its_masked_query_is(string target, string masked)
    {
        var value = Secret();

        await GetAsync(string.Format(target, value));

        var lines = LinesAfterControl();
        lines.Should().NotContain(l => l.Contains(value, StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains(masked, StringComparison.Ordinal));
    }

    /// <summary>
    /// The realtime hub's transport names a connection by the <c>id</c> query parameter, which holds the connection
    /// token and has to stay secret, so it is masked on the hub's routes. The same name on any other route is an
    /// ordinary parameter and is kept.
    /// </summary>
    [Fact]
    public async Task The_hubs_connection_id_in_the_query_is_masked_on_the_hub_and_kept_elsewhere()
    {
        var connection = Secret();
        var ordinary = Secret();

        await GetAsync($"/hubs/realtime?id={connection}");
        await GetAsync($"/hubs/realtime/negotiate?id={connection}");
        await GetAsync($"/api/contents?id={ordinary}");

        var lines = LinesAfterControl();
        lines.Should().NotContain(l => l.Contains(connection, StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains("id={secret}", StringComparison.Ordinal));
        lines.Should().Contain(l => l.Contains($"id={ordinary}", StringComparison.Ordinal), "an id on another route is not a credential");
    }

    private sealed class Lines : ILogEventSink
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> All
        {
            get { lock (_lines) { return [.. _lines]; } }
        }

        public void Emit(LogEvent logEvent)
        {
            var properties = string.Join(" ", logEvent.Properties.Select(p => $"{p.Key}={p.Value}"));
            var line = $"{logEvent.RenderMessage()} {properties} {logEvent.Exception}";
            lock (_lines)
            {
                _lines.Add(line);
            }
        }
    }
}
