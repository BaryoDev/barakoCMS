using System.Collections.Concurrent;
using System.Net;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// What a scratch tenant stores for a sender stays stored: the sweep of each sender lists no scratch tenant, so the real
/// transport behind it, a counting double here, is never asked. Each test also runs the same sender for a real tenant on
/// the same double, so a count of zero is a count that could have moved.
/// </summary>
/// <remarks>
/// The class writes rows under scratch slugs and sweeps the shared tables, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchRunSweepTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ScratchRunSweepTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var slug in _slugs)
        {
            await using var session = Store.LightweightSession(slug);
            session.DeleteWhere<OutboxMessage>(_ => true);
            session.DeleteWhere<PendingBuild>(_ => true);
            session.DeleteWhere<PendingCdnPurge>(_ => true);
            await session.SaveChangesAsync();
        }

        await ScratchSeed.ForgetAsync(Store, _slugs);
    }

    private string NewScratch()
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        return slug;
    }

    private string NewReal()
    {
        var slug = $"sweep-{Guid.NewGuid():N}"[..21];
        _slugs.Add(slug);
        return slug;
    }

    private static string NewUrl() => $"https://sweep-{Guid.NewGuid():N}.example.test/hook";

    /// <summary>The real transport: it records the address of every request it is asked to make.</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _seen = new();

        public IReadOnlyCollection<string> Seen => [.. _seen];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _seen.Enqueue(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    private sealed class FixedClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CountingOutbox : IOutboxTransport
    {
        private readonly ConcurrentQueue<string> _seen = new();

        public IReadOnlyCollection<string> Seen => [.. _seen];

        public Task<OutboxSendResult> SendAsync(OutboxMessage message, CancellationToken ct)
        {
            _seen.Enqueue(message.Url);
            return Task.FromResult(OutboxSendResult.Ok(200, 0));
        }
    }

    [Fact]
    public async Task The_signed_transport_refuses_a_scratch_tenant_s_message_and_makes_no_http_call()
    {
        var handler = new CountingHandler();
        var guard = new OutboundAddressGuard(resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") }), isBlocked: _ => false);
        var transport = new SignedHttpOutboxTransport(
            new FixedClientFactory(handler), _fixture.Services.GetRequiredService<ISecretProtector>(), guard,
            new ConfigurationBuilder().Build(), NullLogger<SignedHttpOutboxTransport>.Instance);
        var url = NewUrl();
        var message = new OutboxMessage { Id = Guid.NewGuid(), Tenant = NewScratch(), Topic = "t", MessageType = "m", Url = url, Body = "{}" };

        var result = await transport.SendAsync(message, Ct);

        result.Delivered.Should().BeFalse();
        result.Error.Should().Contain("not sent");
        handler.Seen.Should().BeEmpty();
    }

    private async Task StoreMessageAsync(string tenant, string url, DateTimeOffset due)
    {
        await using var session = Store.LightweightSession(tenant);
        session.Store(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Tenant = tenant,
            Topic = "t",
            MessageType = "m",
            Url = url,
            Body = "{}",
            CreatedAt = due,
            NextAttemptAt = due,
        });
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_scratch_tenant_s_outbox_message_is_stored_and_the_sweep_never_hands_it_to_the_transport()
    {
        var transport = new CountingOutbox();
        var sender = new OutboxSender(Store, transport, new ConfigurationBuilder().Build(), NullLogger<OutboxSender>.Instance);
        var now = DateTimeOffset.UtcNow.AddHours(1);
        var scratch = NewScratch();
        var scratchUrl = NewUrl();
        await StoreMessageAsync(scratch, scratchUrl, now.AddHours(-1));
        var real = NewReal();
        var realUrl = NewUrl();
        await StoreMessageAsync(real, realUrl, now.AddHours(-1));

        await sender.SweepAllTenantsAsync(now, Ct);
        await using (var control = Store.LightweightSession(real))
        {
            await sender.DeliverDueAsync(control, now, Ct);
        }

        transport.Seen.Should().Contain(realUrl, "the same transport takes a real tenant's message, so a count of zero could have moved");
        transport.Seen.Should().NotContain(scratchUrl);
        await using var check = Store.QuerySession(scratch);
        var stored = await check.Query<OutboxMessage>().SingleAsync(Ct);
        stored.Status.Should().Be(OutboxStatus.Pending);
        stored.Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_scratch_tenant_s_build_hook_row_is_stored_and_the_sweep_never_calls_the_hook()
    {
        var handler = new CountingHandler();
        var clock = new FixedClock();
        var sweeper = new BuildHookSweepService(
            Store, new ConfigurationBuilder().Build(), new FixedClientFactory(handler), _fixture.Services.GetRequiredService<ISecretProtector>(),
            new OutboundAddressGuard(resolve: (_, _) => Task.FromResult(new[] { IPAddress.Parse("203.0.113.10") }), isBlocked: _ => false),
            NullLoggerFactory.Instance, clock);
        var scratch = NewScratch();
        var scratchUrl = NewUrl();
        await StoreBuildAsync(scratch, scratchUrl, clock);
        var real = NewReal();
        var realUrl = NewUrl();
        await StoreBuildAsync(real, realUrl, clock);

        await sweeper.SweepAllTenantsAsync(Ct);
        await using (var control = Store.LightweightSession(real))
        {
            await sweeper.SweepTenantAsync(control, Ct);
        }

        handler.Seen.Should().Contain(u => u.StartsWith(realUrl, StringComparison.Ordinal), "the same sweeper fires a real tenant's row");
        handler.Seen.Should().NotContain(u => u.StartsWith(scratchUrl, StringComparison.Ordinal));
        await using var check = Store.QuerySession(scratch);
        (await check.Query<PendingBuild>().SingleAsync(Ct)).ClaimedAt.Should().BeNull();
    }

    private async Task StoreBuildAsync(string tenant, string url, TimeProvider clock)
    {
        var id = Guid.NewGuid().ToString("N");
        await using var session = Store.LightweightSession(tenant);
        session.Store(new PendingBuild
        {
            Id = id,
            ActionKey = id,
            TenantId = tenant,
            FireAt = clock.GetUtcNow().AddMinutes(-10),
            Parameters = new Dictionary<string, string>
            {
                ["Preset"] = "netlify",
                ["Url"] = url,
                ["WorkflowId"] = Guid.NewGuid().ToString(),
            },
        });
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_scratch_tenant_s_pending_cdn_purge_is_stored_and_neither_sweep_calls_the_provider()
    {
        var handler = new CountingHandler();
        var sender = new CdnPurgeSender(
            Store, new ConfigurationBuilder().Build(), new FixedClientFactory(handler),
            _fixture.Services.GetRequiredService<ISecretProtector>(), NullLoggerFactory.Instance);
        var now = DateTimeOffset.UtcNow.AddHours(1);
        var scratch = NewScratch();
        var scratchZone = await ArrangePurgeAsync(scratch);
        var real = NewReal();
        var realZone = await ArrangePurgeAsync(real);

        await sender.SweepTenantAsync(scratch, now, Ct);
        await sender.SweepAllTenantsAsync(now, Ct);
        handler.Seen.Should().NotContain(u => u.Contains(scratchZone, StringComparison.Ordinal));
        await sender.SweepTenantAsync(real, now, Ct);

        handler.Seen.Should().Contain(u => u.Contains(realZone, StringComparison.Ordinal), "the same sender calls the provider for a real tenant, so a count of zero could have moved");
        handler.Seen.Should().NotContain(u => u.Contains(scratchZone, StringComparison.Ordinal));
        await using var check = Store.QuerySession(scratch);
        (await check.Query<PendingCdnPurge>().SingleAsync(Ct)).ClaimedAt.Should().BeNull("the row was never claimed, so it was never read for sending");
    }

    [Fact]
    public async Task A_whole_tenant_purge_for_a_scratch_tenant_answers_nothing_and_never_calls_the_provider()
    {
        var handler = new CountingHandler();
        var sender = new CdnPurgeSender(
            Store, new ConfigurationBuilder().Build(), new FixedClientFactory(handler),
            _fixture.Services.GetRequiredService<ISecretProtector>(), NullLoggerFactory.Instance);
        var scratch = NewScratch();
        var scratchZone = await ArrangePurgeAsync(scratch);
        var real = NewReal();
        var realZone = await ArrangePurgeAsync(real);

        (await sender.PurgeWholeTenantAsync(scratch, Ct)).Should().BeNull();
        handler.Seen.Should().NotContain(u => u.Contains(scratchZone, StringComparison.Ordinal));
        await sender.PurgeWholeTenantAsync(real, Ct);

        handler.Seen.Should().Contain(u => u.Contains(realZone, StringComparison.Ordinal), "the same sender calls the provider for a real tenant, so a null for the scratch one could have been a miss");
        handler.Seen.Should().NotContain(u => u.Contains(scratchZone, StringComparison.Ordinal));
    }

    private async Task<string> ArrangePurgeAsync(string tenant)
    {
        var zone = "zone" + Guid.NewGuid().ToString("N")[..16];
        var protector = _fixture.Services.GetRequiredService<ISecretProtector>();
        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new CdnPurgeSettings
            {
                Id = CdnPurgeSettings.IdForTenant(tenant),
                TenantSlug = tenant,
                Provider = CdnPurgeProvider.Cloudflare,
                Enabled = true,
                TargetId = zone,
                ProtectedToken = protector.Protect("placeholder-token"),
            });
            await shared.SaveChangesAsync(Ct);
        }

        await using var session = Store.LightweightSession(tenant);
        session.Store(new PendingCdnPurge { Id = Guid.NewGuid(), Tags = [$"{tenant}:content"], WrittenAt = DateTimeOffset.UtcNow.AddHours(-1) });
        await session.SaveChangesAsync(Ct);
        return zone;
    }

    private sealed class FixedClock : TimeProvider
    {
        private readonly DateTimeOffset _now = new(2100, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
