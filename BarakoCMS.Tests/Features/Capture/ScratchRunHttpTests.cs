using System.Net;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// A scratch run's HTTP calls, end to end: through the run that arms the mark, through the webhook action that skips the
/// name lookup for a scratch tenant, and the refusal of a run on a host whose clients are not covered.
/// </summary>
/// <remarks>
/// The transport behind each client is a counting double that must not be reached. The class writes ledger rows and rows
/// under scratch slugs, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchRunHttpTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];
    private readonly List<WebApplicationFactory<Program>> _hosts = [];

    public ScratchRunHttpTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _hosts.ForEach(h => h.Dispose());
        foreach (var slug in _slugs)
        {
            await using var session = Store.LightweightSession(slug);
            session.DeleteWhere<WebhookDelivery>(_ => true);
            await session.SaveChangesAsync();
        }

        await ScratchSeed.ForgetAsync(Store, _slugs);
    }

    private WebApplicationFactory<Program> HostWith(OutboundCaptureHandlerTests.Transport transport)
    {
        var host = _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddHttpClient(HttpClientNames.ExternalApi).ConfigurePrimaryHttpMessageHandler(() => transport);
            OutboundCaptureSwap.Add(services);
        }));
        _hosts.Add(host);
        return host;
    }

    private ScratchTenantRun RunOf(WebApplicationFactory<Program> host, OutboundCaptureCheck? check = null) =>
        new(Store, host.Services, ActivatorUtilities.CreateInstance<ScratchCleaner>(host.Services),
            new ScratchOptions(4, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5),
            new ErasureOptions(), TimeProvider.System, NullLogger<ScratchTenantRun>.Instance, null, check);

    private static string RealHandle() => $"real-{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task A_request_made_inside_a_scratch_run_is_captured_in_the_run_s_capture_and_never_reaches_the_transport()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        var host = HostWith(transport);
        HttpStatusCode status = default;
        string? slugInside = null;
        string? markInside = null;
        IReadOnlyList<CapturedOutbound> items = [];

        var result = await RunOf(host).RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            slugInside = scope.Slug;
            markInside = ScratchRunMark.Slug;
            var client = scope.Services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);
            using var response = await client.PostAsync("https://hooks.example.test/in", new StringContent("{}"), ct);
            status = response.StatusCode;
            items = scope.Services.GetRequiredService<IOutboundCapture>().Items;
            return 1;
        }, Ct);

        result.Cleaned.Should().BeTrue();
        status.Should().Be(HttpStatusCode.OK);
        markInside.Should().Be(slugInside);
        transport.Calls.Should().Be(0);
        items.Should().ContainSingle(i => i.Kind == "request").Which.Fields["host"].Should().Be("hooks.example.test");
    }

    [Fact]
    public async Task The_mark_is_gone_from_the_caller_after_the_run_and_a_request_made_then_reaches_the_transport()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        var host = HostWith(transport);

        var result = await RunOf(host).RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(1);
        }, Ct);

        result.Cleaned.Should().BeTrue();
        ScratchRunMark.Slug.Should().BeNull();
        var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.ExternalApi);
        using var response = await client.GetAsync("https://real.example.test/", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        transport.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_host_whose_http_clients_are_not_covered_has_its_run_refused_and_the_body_never_runs()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        var host = HostWith(transport);
        await using var uncovered = OutboundCaptureCheckTests.Boot(
            module: s => s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new PassThrough())),
            host: s => s.AddHttpClient(HttpClientNames.ExternalApi).ConfigurePrimaryHttpMessageHandler(() => transport)).BuildServiceProvider();
        var ran = false;

        var result = await RunOf(host, new OutboundCaptureCheck(uncovered)).RunAsync(RealHandle(), null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.NotCapturing);
        result.Reason.Should().Contain("HttpClient 'ExternalApi'");
        ran.Should().BeFalse();
        transport.Calls.Should().Be(0);
    }

    private sealed class PassThrough : DelegatingHandler
    {
    }

    private (WebhookAction Action, IDocumentSession Session) Webhook(
        string tenant, IHttpClientFactory factory, OutboundAddressGuard guard)
    {
        var session = Store.LightweightSession(tenant);
        var action = new WebhookAction(factory, session, _fixture.Services.GetRequiredService<ISecretProtector>(), guard, NullLogger<WebhookAction>.Instance);
        return (action, session);
    }

    private static Content AnyContent() =>
        new() { Id = Guid.NewGuid(), ContentType = "article", Status = ContentStatus.Published, Data = new() { ["Title"] = "x" } };

    [Fact]
    public async Task A_webhook_in_a_scratch_tenant_does_no_name_lookup_and_the_capture_answers_it()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        await using var provider = OutboundCaptureHandlerTests.Host(transport);
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        provider.GetRequiredService<OutboundCaptureRegistry>().Begin(slug);
        var lookups = 0;
        var guard = new OutboundAddressGuard(
            resolve: (_, _) => { Interlocked.Increment(ref lookups); return Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") }); },
            isBlocked: _ => false);
        var (action, session) = Webhook(slug, provider.GetRequiredService<IHttpClientFactory>(), guard);
        await using var held = session;

        var result = await action.RunAsync(new() { ["Url"] = "https://hooks.scratch-only.example.test/in" }, AnyContent(), Ct);

        result.Succeeded.Should().BeTrue(result.Error);
        lookups.Should().Be(0);
        transport.Calls.Should().Be(0);
        provider.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!.Items.Should().ContainSingle(i => i.Kind == "request")
            .Which.Fields["host"].Should().Be("hooks.scratch-only.example.test");
    }

    [Fact]
    public async Task A_webhook_in_a_real_tenant_looks_the_name_up_and_goes_through_to_the_transport()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        await using var provider = OutboundCaptureHandlerTests.Host(transport);
        var tenant = $"hook-{Guid.NewGuid():N}"[..20];
        _slugs.Add(tenant);
        var lookups = 0;
        var guard = new OutboundAddressGuard(
            resolve: (_, _) => { Interlocked.Increment(ref lookups); return Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") }); },
            isBlocked: _ => false);
        var (action, session) = Webhook(tenant, provider.GetRequiredService<IHttpClientFactory>(), guard);
        await using var held = session;

        var result = await action.RunAsync(new() { ["Url"] = "https://hooks.real-tenant.example.test/in" }, AnyContent(), Ct);

        lookups.Should().Be(1);
        transport.Calls.Should().Be(1);
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task A_webhook_in_a_scratch_tenant_to_an_address_written_as_a_number_is_still_checked_by_the_guard()
    {
        var transport = new OutboundCaptureHandlerTests.Transport();
        await using var provider = OutboundCaptureHandlerTests.Host(transport);
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        provider.GetRequiredService<OutboundCaptureRegistry>().Begin(slug);
        var (action, session) = Webhook(slug, provider.GetRequiredService<IHttpClientFactory>(), new OutboundAddressGuard());
        await using var held = session;

        var result = await action.RunAsync(new() { ["Url"] = "http://127.0.0.1/in" }, AnyContent(), Ct);

        result.Succeeded.Should().BeFalse();
        transport.Calls.Should().Be(0);
        provider.GetRequiredService<OutboundCaptureRegistry>().Find(slug)!.Items.Should().BeEmpty();
    }
}
