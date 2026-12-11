using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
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

    /// <summary>The framework's factory behind a wrapper that notes each name a handler chain was asked for.</summary>
    private sealed class RecordingFactory(IHttpClientFactory inner) : IHttpClientFactory, IHttpMessageHandlerFactory
    {
        public List<string> Names { get; } = [];

        public HttpClient CreateClient(string name) => inner.CreateClient(name);

        public HttpMessageHandler CreateHandler(string name)
        {
            lock (Names)
            {
                Names.Add(name);
            }

            return ((IHttpMessageHandlerFactory)inner).CreateHandler(name);
        }
    }

    private static bool CaptureComesFirst(HttpMessageHandler chain)
    {
        for (var handler = chain; handler is not null; handler = (handler as DelegatingHandler)?.InnerHandler)
        {
            if (handler is OutboundCaptureHandler)
            {
                return true;
            }

            if (handler.GetType().Namespace?.StartsWith("Microsoft.Extensions.Http", StringComparison.Ordinal) != true)
            {
                return false;
            }
        }

        return false;
    }

    [Fact]
    public async Task A_host_with_the_defaults_has_the_capture_handler_in_front_of_every_client_and_the_check_names_no_client()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(host: s => s.AddHttpClient("late-registered")).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Should().BeEmpty(report.Describe());
        CaptureComesFirst(provider.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler("late-registered"))
            .Should().BeTrue("a client with no settings is covered by the default chain the check reads");
    }

    [Fact]
    public async Task A_default_handler_a_module_registered_before_core_stands_in_front_and_the_check_names_the_clients_behind_it()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(
            module: s => s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new PassThrough())),
            host: s => s.AddHttpClient("late-registered").ConfigureHttpClient(_ => { })).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Ok.Should().BeFalse();
        report.Uncaptured.Select(u => u.Seam).Should()
            .Contain($"HttpClient '{HttpClientNames.ExternalApi}'")
            .And.Contain("HttpClient 'late-registered'", "a name registered with settings is read by name")
            .And.Contain("HttpClient ''", "the default name is always read")
            .And.Contain($"HttpClient '{OutboundCaptureCheck.ProbeName}'", "a name nothing registered is read through the probe");
        report.Uncaptured.Should().OnlyContain(u => u.Seam.StartsWith("HttpClient '"));
        report.Describe().Should().Contain($"HttpClient '{HttpClientNames.ExternalApi}' resolves to");
    }

    [Fact]
    public async Task A_client_registered_with_no_settings_is_not_listed_by_name_and_is_named_through_the_default_and_the_probe()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(
            module: s => s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new PassThrough())),
            host: s => s.AddHttpClient("bare")).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Ok.Should().BeFalse();
        report.Uncaptured.Select(u => u.Seam).Should().NotContain("HttpClient 'bare'")
            .And.Contain("HttpClient ''").And.Contain($"HttpClient '{OutboundCaptureCheck.ProbeName}'");
    }

    [Fact]
    public async Task A_host_that_never_added_the_capture_has_its_clients_named()
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddHttpClient("outside-core").ConfigureHttpClient(_ => { });
        await using var provider = services.BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Select(u => u.Seam).Should()
            .Contain("HttpClient 'outside-core'")
            .And.Contain("HttpClient ''")
            .And.Contain($"HttpClient '{OutboundCaptureCheck.ProbeName}'");
    }

    [Fact]
    public async Task Running_the_check_again_asks_the_factory_for_the_same_names_so_its_options_cache_does_not_grow()
    {
        var services = OutboundCaptureCheckTests.Boot(host: s => s.AddHttpClient("late-registered").ConfigureHttpClient(_ => { }));
        var real = services.Single(d => d.ServiceType == typeof(IHttpClientFactory));
        services.Remove(real);
        services.AddSingleton(sp => new RecordingFactory((IHttpClientFactory)real.ImplementationFactory!(sp)));
        services.AddSingleton<IHttpClientFactory>(sp => sp.GetRequiredService<RecordingFactory>());
        services.AddSingleton<IHttpMessageHandlerFactory>(sp => sp.GetRequiredService<RecordingFactory>());
        await using var provider = services.BuildServiceProvider();
        var recorder = provider.GetRequiredService<RecordingFactory>();
        var check = new OutboundCaptureCheck(provider);

        check.Run();
        var afterOne = recorder.Names.Distinct().Order().ToList();
        for (var i = 0; i < 20; i++)
        {
            check.Run();
        }

        afterOne.Should().Contain(OutboundCaptureCheck.ProbeName).And.Contain("late-registered");
        recorder.Names.Distinct().Order().Should().Equal(afterOne, "each run reads the names the first run read and makes no new one");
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
