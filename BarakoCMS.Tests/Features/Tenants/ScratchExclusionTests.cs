using System.Net;
using System.Net.Http.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Features.Public.Events;
using barakoCMS.Features.Workflows.Callbacks.Receive;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Realtime;
using barakoCMS.Models;
using BarakoCMS.Tests.Builders;
using FluentAssertions;
using JasperFx.Events;
using Marten;
using Marten.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A scratch tenant is in no list, sweep, partition list, projection, commit listener, realtime feed, cache
/// purge, metric series or tenant export, and a real tenant whose handle holds the prefix text is in all of them.
/// </summary>
[Collection("IntegrationSerial")]
public class ScratchExclusionTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ScratchExclusionTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await ScratchSeed.ForgetAsync(Store, _slugs);

    private string Scratch()
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        return slug;
    }

    private string Real(string? prefix = null)
    {
        var slug = $"{prefix}real-{Guid.NewGuid():N}"[..32];
        _slugs.Add(slug);
        return slug;
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)).Build();

    // Content is stored under the alias "contents".
    private string PartitionsSql => $"select distinct tenant_id from {Store.Options.DatabaseSchemaName}.mt_doc_contents";

    private async Task StoreTenantRowAsync(string slug)
    {
        await using var shared = Store.LightweightSession();
        shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = TenantStatus.Active });
        await shared.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task The_partition_list_read_from_rows_leaves_a_scratch_slug_out_and_keeps_a_real_one_with_the_prefix_text()
    {
        var scratch = Scratch();
        var real = Real("acme-cfgtest-");
        await ScratchSeed.WriteAsync(Store, scratch, 1, Ct);
        await ScratchSeed.WriteAsync(Store, real, 1, Ct);

        var listed = await TenantPartitions.ListAsync(Store, Config(), PartitionsSql, Ct);

        listed.Should().NotContain(scratch, "a scratch tenant holds content, and the rows are what this list reads in Single");
        listed.Should().Contain(real, "a handle that only holds the prefix text is a real tenant's");
    }

    [Theory]
    [InlineData(TenancyOptions.ModeKey, "Multi")]
    [InlineData(DatabaseTenancy.EnabledKey, "true")]
    public async Task The_partition_list_read_from_the_registry_leaves_a_scratch_slug_out(string key, string value)
    {
        var scratch = Scratch();
        var real = Real("acme-cfgtest-");
        await StoreTenantRowAsync(scratch);
        await StoreTenantRowAsync(real);

        var listed = await TenantPartitions.ListAsync(Store, Config((key, value)), PartitionsSql, Ct);

        listed.Should().NotContain(scratch, "even a registry row for the slug does not put it in a sweep");
        listed.Should().Contain(real);
    }

    [Fact]
    public async Task The_registry_read_leaves_a_scratch_slug_out()
    {
        var scratch = Scratch();
        await StoreTenantRowAsync(scratch);

        (await TenantPartitions.FromRegistryAsync(Store, Ct)).Should().NotContain(scratch);
    }

    [Fact]
    public void The_metric_label_gives_every_scratch_tenant_one_value_and_a_real_tenant_its_own()
    {
        MetricTenantLabel.For(ScratchTenants.NewSlug(), true).Should().Be("scratch");
        MetricTenantLabel.For(ScratchTenants.NewSlug(), true).Should().Be(MetricTenantLabel.For(ScratchTenants.NewSlug(), true),
            "no run makes a series of its own");
        MetricTenantLabel.For("acme-cfgtest-club", true).Should().Be("acme-cfgtest-club");
        MetricTenantLabel.For(ScratchTenants.NewSlug(), false).Should().Be(MetricTenantLabel.AllTenants);
    }

    [Fact]
    public async Task A_scratch_tenant_is_not_in_the_tenant_list_and_cannot_be_exported_or_erased_by_handle()
    {
        var scratch = Scratch();
        await ScratchSeed.WriteAsync(Store, scratch, 1, Ct);
        var client = await _fixture.CreateClientAsync("SuperAdmin");

        var list = await client.GetAsync("/api/tenants", Ct);
        var export = await client.GetAsync($"/api/tenants/{scratch}/export", Ct);
        var erase = await client.PostAsync($"/api/tenants/{scratch}/erase", JsonContent.Create(new { confirm = scratch }), Ct);

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        (await list.Content.ReadAsStringAsync(Ct)).Should().NotContain(scratch);
        export.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the handle is not one a tenant can have");
        erase.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_scratch_tenants_commit_is_not_broadcast_to_a_subscriber_and_a_real_tenants_is()
    {
        var host = _fixture.WithSettings(new Dictionary<string, string?> { ["Delivery:Events:Enabled"] = "true" });
        var broadcaster = host.Services.GetRequiredService<ContentChangeBroadcaster>();
        var type = "scratch_" + Guid.NewGuid().ToString("n")[..8];
        var scratch = Scratch();
        var real = Real();
        using var onScratch = broadcaster.TrySubscribe(scratch, [type], "scratch-test", 1000, 0, out _)!;
        using var onReal = broadcaster.TrySubscribe(real, [type], "scratch-test", 1000, 0, out _)!;

        foreach (var slug in new[] { scratch, real })
        {
            using var scope = host.Services.CreateScopeForTenant(slug);
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new ContentTypeBuilder().Named(type).PubliclyDeliverable().WithTitleAndSlug().Build());
            await session.SaveChangesAsync(Ct);
            var title = "s-" + Guid.NewGuid().ToString("n")[..8];
            await scope.ServiceProvider.GetRequiredService<IContentWriter>().CreateAsync(new ContentCreated(
                Guid.NewGuid(), type, new Dictionary<string, object> { ["Title"] = title, ["Slug"] = title },
                ContentStatus.Published, Guid.NewGuid(), title, SensitivityLevel.Public, DateTime.UtcNow), Ct);
            await session.SaveChangesAsync(Ct);
        }

        onReal.Reader.TryPeek(out _).Should().BeTrue("the same write under a real tenant is announced, so the silence below is the guard");
        onScratch.Reader.TryPeek(out _).Should().BeFalse("a scratch tenant's commit is not news");
    }

    private static (IDocumentSession Session, IChangeSet Commit) CommitOf(string tenantId, params object[] inserted)
    {
        var session = Substitute.For<IDocumentSession>();
        session.TenantId.Returns(tenantId);
        var commit = Substitute.For<IChangeSet>();
        commit.GetEvents().Returns(Array.Empty<IEvent>());
        commit.Inserted.Returns(inserted);
        commit.Updated.Returns(Array.Empty<object>());
        return (session, commit);
    }

    [Fact]
    public async Task The_realtime_listener_sends_no_notice_for_a_scratch_tenants_commit_and_does_for_a_real_one()
    {
        var hub = Substitute.For<IHubContext<RealtimeHub>>();
        var listener = new RealtimeEventListener(
            hub, new TopicRegistry([]), null!, () => Store, NullLogger<RealtimeEventListener>.Instance);
        var run = new WorkflowRun { Id = Guid.NewGuid() };

        var (real, realCommit) = CommitOf(Real(), run);
        await listener.AfterCommitAsync(real, realCommit, Ct);
        _ = hub.Received().Clients;
        hub.ClearReceivedCalls();

        var (scratch, scratchCommit) = CommitOf(Scratch(), run);
        await listener.AfterCommitAsync(scratch, scratchCommit, Ct);

        _ = hub.DidNotReceive().Clients;
    }

    [Fact]
    public async Task The_cdn_purge_listener_looks_at_nothing_for_a_scratch_tenants_commit_and_does_for_a_real_one()
    {
        var listener = ActivatorUtilities.CreateInstance<CdnPurgeListener>(_fixture.Services);

        var (real, realCommit) = CommitOf(Real(), new Content { Id = Guid.NewGuid(), ContentType = "x" });
        await listener.AfterCommitAsync(real, realCommit, Ct);
        _ = real.Received().DocumentStore;

        var (scratch, scratchCommit) = CommitOf(Scratch(), new Content { Id = Guid.NewGuid(), ContentType = "x" });
        await listener.AfterCommitAsync(scratch, scratchCommit, Ct);

        _ = scratch.DidNotReceive().DocumentStore;
    }

    [Fact]
    public async Task The_workflow_projection_queues_nothing_for_a_scratch_tenants_events_and_looks_at_a_real_ones()
    {
        var services = Substitute.For<IServiceProvider>();
        var projection = new WorkflowProjection(services);
        var ops = Substitute.For<IDocumentOperations>();

        foreach (var (tenant, looked) in new[] { (Real(), true), (Scratch(), false) })
        {
            services.ClearReceivedCalls();
            var id = Guid.NewGuid();
            var created = Substitute.For<IEvent<ContentCreated>>();
            created.TenantId.Returns(tenant);
            created.Data.Returns(new ContentCreated(
                id, "scratch_type", new Dictionary<string, object>(), ContentStatus.Published, Guid.NewGuid(), null, SensitivityLevel.Public, DateTime.UtcNow));
            var updated = Substitute.For<IEvent<ContentUpdated>>();
            updated.TenantId.Returns(tenant);
            updated.Data.Returns(new ContentUpdated(id, new Dictionary<string, object>(), Guid.NewGuid(), null, DateTime.UtcNow));
            var transitioned = Substitute.For<IEvent<ContentTransitioned>>();
            transitioned.TenantId.Returns(tenant);
            transitioned.Data.Returns(new ContentTransitioned(id, "go", "draft", "live", Guid.NewGuid(), DateTime.UtcNow));
            var status = Substitute.For<IEvent<ContentStatusChanged>>();
            status.TenantId.Returns(tenant);
            status.Data.Returns(new ContentStatusChanged(id, ContentStatus.Published, Guid.NewGuid(), DateTime.UtcNow));

            try
            {
                await projection.Project(created, ops, Ct);
                await projection.Project(updated, ops, Ct);
                await projection.Project(transitioned, ops, Ct);
                await projection.Project(status, ops, Ct);
            }
            catch (Exception) when (looked)
            {
                // A real tenant's event goes on into the engine, which a substitute services cannot satisfy.
            }

            (services.ReceivedCalls().Any() || ops.ReceivedCalls().Any()).Should().Be(looked,
                looked ? "a real tenant's event reaches the engine" : "a scratch tenant's event stops at the first line");
            ops.ClearReceivedCalls();
        }
    }

    [Fact]
    public async Task A_scratch_tenant_has_no_content_types_of_the_default_account()
    {
        var scratch = Scratch();
        await using var query = Store.QuerySession();

        var account = await barakoCMS.Infrastructure.Services.AccountContentTypes.AccountOfAsync(query, scratch, Ct);
        var other = await barakoCMS.Infrastructure.Services.AccountContentTypes.AccountOfAsync(query, ScratchTenants.NewSlug(), Ct);

        account.Should().NotBe(TenantAccount.DefaultId, "a scratch tenant has no registry row, and the lookup would fall back to the default account");
        other.Should().Be(account);
    }

    [Fact]
    public async Task A_workflow_callback_address_that_names_a_scratch_slug_is_unknown_before_any_read_and_a_real_slug_is_looked_up()
    {
        var store = Substitute.For<IDocumentStore>();
        store.QuerySession(Arg.Any<string>()).Returns(_ => throw new InvalidOperationException("a read was made"));
        var receiver = ActivatorUtilities.CreateInstance<CallbackReceiver>(_fixture.Services, store);
        var id = new string('a', 43);

        var scratch = await receiver.ReceiveAsync(ScratchTenants.NewSlug(), id, ReadOnlyMemory<byte>.Empty, Ct);
        var shouting = await receiver.ReceiveAsync(ScratchTenants.NewSlug().ToUpperInvariant(), id, ReadOnlyMemory<byte>.Empty, Ct);
        store.DidNotReceive().QuerySession(Arg.Any<string>());
        var real = async () => await receiver.ReceiveAsync("acme-cfgtest-club", id, ReadOnlyMemory<byte>.Empty, Ct);

        scratch.Status.Should().Be(CallbackStatus.Unknown, "the answer an unknown tenant gets");
        shouting.Status.Should().Be(CallbackStatus.Unknown, "the address is lowered before it is read");
        await real.Should().ThrowAsync<InvalidOperationException>("in Single mode any other slug is read, which is what the scratch refusal comes before");
    }
}
