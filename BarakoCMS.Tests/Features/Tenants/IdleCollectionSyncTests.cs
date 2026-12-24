using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Sync;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Which tenants a collection sync pass visits. A visit to a due sync shows as its
/// <see cref="CollectionSync.LastRunAt"/>: the feed address is refused before any call, and a refused
/// run is still recorded.
/// </summary>
[Collection("Integration1")]
public class IdleCollectionSyncTests
{
    private readonly IntegrationTestFixture _fixture;

    public IdleCollectionSyncTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplication? _single;

    private static WebApplication? _multi;

    [Fact]
    public async Task An_idle_pass_sends_the_same_commands_at_2_and_100_tenants()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);
        await IdleTenantsAsync(jobs, 0, 2);
        var few = await DatabaseCommandCounter.RecordAsync(() => service.TrySweepAsync(DateTime.UtcNow, Ct));
        await IdleTenantsAsync(jobs, 2, 100);

        var many = await DatabaseCommandCounter.RecordAsync(() => service.TrySweepAsync(DateTime.UtcNow, Ct));

        few.Should().NotBeEmpty();
        many.Count.Should().Be(few.Count);
    }

    [Fact]
    public async Task A_pass_reads_no_tenant_document()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);

        var commands = await DatabaseCommandCounter.RecordAsync(() => service.TrySweepAsync(DateTime.UtcNow, Ct));

        var registry = commands.Where(sql => sql.Contains("mt_doc_tenants")).ToList();
        registry.Should().NotBeEmpty();
        registry.Should().OnlyContain(sql => sql.Contains("Status"));
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task A_sync_made_after_a_pass_runs_on_the_next_one(TenancyMode mode)
    {
        var (jobs, service) = await StartAsync(mode);
        await jobs.TenantAsync("first");
        await jobs.TenantAsync("second");
        await service.TrySweepAsync(DateTime.UtcNow, Ct);
        await jobs.StoreAsync("second", Sync());

        await service.TrySweepAsync(DateTime.UtcNow, Ct);

        (await RanAsync(jobs, "second")).Should().BeTrue();
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task A_due_sync_runs_where_it_did_before_and_nowhere_else(TenancyMode mode)
    {
        var (jobs, service) = await StartAsync(mode);
        await jobs.TenantAsync("active");
        await jobs.TenantAsync("disabled");
        await jobs.TenantAsync("suspended", TenantStatus.Suspended);
        await jobs.TenantAsync("archived", TenantStatus.Archived);
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        await jobs.StoreAsync("disabled", Sync(enabled: false));
        foreach (var partition in new[] { "active", "suspended", "archived", "erased", "unregistered", StorageConstants.DefaultTenantId })
        {
            await jobs.StoreAsync(partition, Sync());
        }

        await service.TrySweepAsync(DateTime.UtcNow, Ct);

        (await RanAsync(jobs, "active")).Should().BeTrue();
        (await RanAsync(jobs, StorageConstants.DefaultTenantId)).Should().Be(mode == TenancyMode.Single);
        foreach (var partition in new[] { "disabled", "suspended", "archived", "erased", "unregistered" })
        {
            (await RanAsync(jobs, partition)).Should().BeFalse("{0} was not visited before either", partition);
        }
    }

    [Fact]
    public async Task With_enforcement_on_each_active_tenant_with_a_due_sync_still_runs_it()
    {
        var host = await EnforcedDatabaseHost.BuildAsync(
            _fixture.ConnectionString, Ct, modules => modules.Discover = false);
        var jobs = new TenantJobs(host);
        await jobs.TenantAsync("first");
        await jobs.TenantAsync("second");
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        foreach (var partition in new[] { "first", "second", "erased", StorageConstants.DefaultTenantId })
        {
            await jobs.StoreAsync(partition, Sync());
        }

        await Service(host).TrySweepAsync(DateTime.UtcNow, Ct);

        foreach (var partition in new[] { "first", "second", StorageConstants.DefaultTenantId })
        {
            (await RanAsync(jobs, partition)).Should().BeTrue("{0} has a due sync", partition);
        }

        (await RanAsync(jobs, "erased")).Should().BeFalse();
    }

    private static CollectionSyncService Service(WebApplication host) => new(
        host.Services, new TenantJobs(host).Store, new TenantJobs(host).Configuration,
        NullLogger<CollectionSyncService>.Instance);

    private static CollectionSync Sync(bool enabled = true) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Feed",
        Slug = "feed",
        ContentType = "article",
        Source = SyncSource.Feed,
        FeedUrl = "http://127.0.0.1/feed",
        Enabled = enabled,
    };

    private static async Task<bool> RanAsync(TenantJobs jobs, string partition)
    {
        await using var session = jobs.Store.LightweightSession(partition);
        return (await session.Query<CollectionSync>().ToListAsync(Ct)).Any(s => s.LastRunAt is not null);
    }

    /// <summary>Tenants with nothing to sync: every other one holds a disabled sync.</summary>
    private static async Task IdleTenantsAsync(TenantJobs jobs, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            var slug = await jobs.TenantAsync($"idle-{i:000}");
            if (i % 2 == 0)
            {
                await jobs.StoreAsync(slug, Sync(enabled: false));
            }
        }
    }

    private async Task<(TenantJobs Jobs, CollectionSyncService Service)> StartAsync(TenancyMode mode)
    {
        var host = mode == TenancyMode.Multi
            ? _multi ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode)
            : _single ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode);
        var jobs = new TenantJobs(host);
        await jobs.ResetAsync();
        await jobs.Store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(CollectionSync), Ct);
        return (jobs, Service(host));
    }
}
