using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The check reads the handler chain of every client the HTTP factory can build. A host whose chain does not start
/// with the capture handler, or whose factory cannot be read, is named, and nothing is sent to find it.
/// </summary>
public class OutboundCaptureHttpCheckTests
{
    private sealed class PassThrough : DelegatingHandler
    {
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public async Task A_host_with_the_defaults_has_the_capture_handler_in_front_of_every_client_and_the_check_names_no_client()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(host: s => s.AddHttpClient("late-registered")).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Should().BeEmpty(report.Describe());
    }

    [Fact]
    public async Task A_default_handler_a_module_registered_before_core_stands_in_front_and_the_check_names_the_clients_behind_it()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(
            module: s => s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new PassThrough())),
            host: s => s.AddHttpClient("late-registered")).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Ok.Should().BeFalse();
        report.Uncaptured.Select(u => u.Seam).Should().Contain($"HttpClient '{HttpClientNames.ExternalApi}'").And.Contain("HttpClient 'late-registered'");
        report.Uncaptured.Should().OnlyContain(u => u.Seam.StartsWith("HttpClient '"));
        report.Describe().Should().Contain($"HttpClient '{HttpClientNames.ExternalApi}' resolves to");
    }

    [Fact]
    public async Task A_host_that_never_added_the_capture_has_its_clients_named()
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddHttpClient("outside-core");
        await using var provider = services.BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Select(u => u.Seam).Should().Contain("HttpClient 'outside-core'");
    }

    [Fact]
    public async Task A_factory_that_is_not_the_framework_s_is_named_because_its_clients_cannot_be_read()
    {
        var services = OutboundCaptureCheckTests.Boot(host: s => s.AddSingleton<IHttpClientFactory, StubFactory>());
        await using var provider = services.BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Should().ContainSingle().Which.Seam.Should().Be(nameof(IHttpClientFactory));
    }

    [Fact]
    public async Task A_host_with_no_http_factory_gets_no_entry_for_it()
    {
        var bare = new ServiceCollection();
        bare.AddScoped<TenantContext>();
        await using var none = bare.BuildServiceProvider();

        var report = new OutboundCaptureCheck(none).Run();

        report.Uncaptured.Should().NotContain(u => u.Seam.StartsWith("HttpClient") || u.Seam == nameof(IHttpClientFactory));
    }
}
