using System.Globalization;
using barakoCMS.Features.Site.ShareLinks;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Rollups;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using R = BarakoCMS.Tests.RollupProbe;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Which tenants a rollup sweep tick visits. A visit to a tenant with a rollup shows as the day its
/// <see cref="RollupSweepState"/> reaches. No tenant here holds a header entry, so nothing is marked
/// and no job is queued.
/// </summary>
[Collection("Integration1")]
public class IdleRollupSweepTests
{
    private readonly IntegrationTestFixture _fixture;

    public IdleRollupSweepTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplication? _single;

    private static WebApplication? _multi;

    private const string Noon = "2026-11-30T12:00:00Z";

    private static readonly DateOnly Day = new(2026, 11, 30);

    [Fact]
    public async Task An_idle_tick_sends_the_same_commands_at_2_and_100_tenants()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);
        await IdleTenantsAsync(jobs, 0, 2);
        var few = await DatabaseCommandCounter.RecordAsync(() => service.SweepAllAsync(Ct));
        await IdleTenantsAsync(jobs, 2, 100);

        var many = await DatabaseCommandCounter.RecordAsync(() => service.SweepAllAsync(Ct));

        few.Should().NotBeEmpty();
        many.Count.Should().Be(few.Count);
    }

    [Fact]
    public async Task A_tick_reads_no_tenant_document()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);

        var commands = await DatabaseCommandCounter.RecordAsync(() => service.SweepAllAsync(Ct));

        var registry = commands.Where(sql => sql.Contains("mt_doc_tenants")).ToList();
        registry.Should().NotBeEmpty();
        registry.Should().OnlyContain(sql => sql.Contains("Status"));
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task A_rollup_made_after_a_tick_is_swept_on_the_next_one(TenancyMode mode)
    {
        var (jobs, service) = await StartAsync(mode);
        await jobs.TenantAsync("first");
        await jobs.TenantAsync("second");
        await service.SweepAllAsync(Ct);
        await jobs.StoreAsync("second", HeaderType());

        await service.SweepAllAsync(Ct);

        (await StateAsync(jobs, "second"))!.Day.Should().Be(Day);
    }

    [Fact]
    public async Task A_tenant_with_nothing_new_is_swept_again_when_its_own_day_turns()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);
        await jobs.TenantAsync("manila");
        await jobs.TenantAsync("utc");
        await jobs.StoreAsync("manila", HeaderType());
        await jobs.StoreAsync("manila", Zone("Asia/Manila"));
        await jobs.StoreAsync("utc", HeaderType());
        await service.SweepAllAsync(Ct);

        service.SweepTime = At("2026-11-30T16:10:00Z");
        await service.SweepAllAsync(Ct);

        (await StateAsync(jobs, "manila"))!.Day.Should().Be(Day.AddDays(1), "it is 1 December in Manila");
        (await StateAsync(jobs, "utc"))!.Day.Should().Be(Day);
    }

    [Fact]
    public async Task An_unfinished_sweep_whose_rollups_are_gone_is_still_closed()
    {
        var (jobs, service) = await StartAsync(TenancyMode.Multi);
        await jobs.TenantAsync("removed");
        await jobs.TenantAsync("other");
        await jobs.StoreAsync("removed", new RollupSweepState { Day = Day, HeaderType = "gone" });

        await service.SweepAllAsync(Ct);

        (await StateAsync(jobs, "removed"))!.Done.Should().BeTrue();
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task A_rollup_is_swept_where_it_was_before_and_nowhere_else(TenancyMode mode)
    {
        var (jobs, service) = await StartAsync(mode);
        await jobs.TenantAsync("active");
        await jobs.TenantAsync("suspended", TenantStatus.Suspended);
        await jobs.TenantAsync("archived", TenantStatus.Archived);
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        foreach (var partition in new[] { "active", "suspended", "archived", "erased", "unregistered", StorageConstants.DefaultTenantId })
        {
            await jobs.StoreAsync(partition, HeaderType());
        }

        await service.SweepAllAsync(Ct);

        (await StateAsync(jobs, "active")).Should().NotBeNull();
        (await StateAsync(jobs, StorageConstants.DefaultTenantId) is not null).Should().Be(mode == TenancyMode.Single);
        foreach (var partition in new[] { "suspended", "archived", "erased", "unregistered" })
        {
            (await StateAsync(jobs, partition)).Should().BeNull("{0} was not visited before either", partition);
        }
    }

    [Fact]
    public async Task With_enforcement_on_each_active_tenant_with_a_rollup_is_still_swept()
    {
        var host = await EnforcedDatabaseHost.BuildAsync(
            _fixture.ConnectionString, Ct, modules => modules.Discover = false);
        var jobs = new TenantJobs(host);
        await jobs.TenantAsync("first");
        await jobs.TenantAsync("second");
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        foreach (var partition in new[] { "first", "second", "erased", StorageConstants.DefaultTenantId })
        {
            await jobs.StoreAsync(partition, HeaderType());
        }

        await Service(host).SweepAllAsync(Ct);

        foreach (var partition in new[] { "first", "second", StorageConstants.DefaultTenantId })
        {
            (await StateAsync(jobs, partition)).Should().NotBeNull("{0} has a rollup", partition);
        }

        (await StateAsync(jobs, "erased")).Should().BeNull();
    }

    private static FakeTimeProvider At(string utc) => new(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture));

    private static RollupSweepService Service(WebApplication host) => new(
        new TenantJobs(host).Store, new TenantJobs(host).Configuration, NullLogger<RollupSweepService>.Instance)
    {
        SweepTime = At(Noon),
    };

    private static ContentTypeDefinition HeaderType()
    {
        var name = "ih" + Guid.NewGuid().ToString("n")[..10];
        return new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = name,
            DisplayName = name,
            Fields =
            [
                R.Plain("Name", "string"),
                R.Rollup("Count", "int", "line", "Teacher", "count", windowKey: "createdAt", window: "thisMonth"),
            ],
        };
    }

    private static Content Zone(string zone) => new()
    {
        Id = Guid.NewGuid(),
        ContentType = ShareLinkKeys.SiteType,
        Status = ContentStatus.Published,
        Data = new Dictionary<string, object> { ["TimeZone"] = zone },
    };

    private static async Task<RollupSweepState?> StateAsync(TenantJobs jobs, string partition)
    {
        await using var session = jobs.Store.LightweightSession(partition);
        return await session.LoadAsync<RollupSweepState>(RollupSweepState.Key, Ct);
    }

    /// <summary>Tenants with nothing to sweep: every other one holds a type that has no rollup.</summary>
    private static async Task IdleTenantsAsync(TenantJobs jobs, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            var slug = await jobs.TenantAsync($"idle-{i:000}");
            if (i % 2 == 0)
            {
                await jobs.StoreAsync(slug, new ContentTypeDefinition
                {
                    Id = Guid.NewGuid(), Name = "plain", DisplayName = "plain", Fields = [R.Plain("Name", "string")],
                });
            }
        }
    }

    private async Task<(TenantJobs Jobs, RollupSweepService Service)> StartAsync(TenancyMode mode)
    {
        var host = mode == TenancyMode.Multi
            ? _multi ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode)
            : _single ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode);
        var jobs = new TenantJobs(host);
        await jobs.ResetAsync();
        foreach (var type in new[] { typeof(ContentTypeDefinition), typeof(RollupSweepState), typeof(Content) })
        {
            await jobs.Store.Advanced.Clean.DeleteDocumentsByTypeAsync(type, Ct);
        }

        return (jobs, Service(host));
    }
}
