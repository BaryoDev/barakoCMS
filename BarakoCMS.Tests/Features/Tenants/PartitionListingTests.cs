using JasperFx;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>Which partitions the tenant list holds, and how much of the registry it reads to say so.</summary>
[Collection("Integration1")]
public class PartitionListingTests
{
    private const string PartitionsSql = "select distinct tenant_id from public.mt_doc_workflow_runs";

    private readonly IntegrationTestFixture _fixture;

    public PartitionListingTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplication? _single;

    private static WebApplication? _multi;

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task The_list_reads_no_tenant_document_beyond_what_erasure_asks_for(TenancyMode mode)
    {
        var jobs = await JobsAsync(mode);
        await jobs.TenantAsync("kept");

        var commands = await DatabaseCommandCounter.RecordAsync(
            () => TenantPartitions.ListAsync(jobs.Store, jobs.Configuration, PartitionsSql, Ct));

        var registry = commands.Where(sql => sql.Contains("mt_doc_tenants")).ToList();
        registry.Should().NotBeEmpty();
        registry.Should().OnlyContain(sql => sql.Contains("Erasure"));
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task Erased_tenants_are_left_out_and_every_other_partition_is_listed_as_before(TenancyMode mode)
    {
        var jobs = await JobsAsync(mode);
        await SeedAsync(jobs);
        await WithoutStatusAsync(jobs, "no-status");

        var listed = await TenantPartitions.ListAsync(jobs.Store, jobs.Configuration, PartitionsSql, Ct);

        string[] registered = ["kept", "suspended", "archived", "no-status"];
        listed.Should().BeEquivalentTo(mode == TenancyMode.Multi
            ? registered
            : [.. registered, "unregistered", StorageConstants.DefaultTenantId]);
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task The_active_list_holds_active_tenants_and_those_stored_without_a_status(TenancyMode mode)
    {
        var jobs = await JobsAsync(mode);
        await SeedAsync(jobs);
        await WithoutStatusAsync(jobs, "no-status");

        var active = await TenantPartitions.ActiveSlugsAsync(jobs.Store, Ct);

        active.Should().BeEquivalentTo("kept", "no-status");
    }

    [Theory]
    [InlineData(TenancyMode.Single)]
    [InlineData(TenancyMode.Multi)]
    public async Task The_active_list_reads_a_stored_IsActive_flag_as_the_tenant_model_does(TenancyMode mode)
    {
        var jobs = await JobsAsync(mode);
        await StoredAsync(jobs, "off-no-status", """{"IsActive": false}""");
        await StoredAsync(jobs, "off-status-0", """{"IsActive": false, "Status": 0}""");
        await StoredAsync(jobs, "on-status-0", """{"IsActive": true, "Status": 0}""");
        await StoredAsync(jobs, "neither", "{}");
        await StoredAsync(jobs, "on-status-1", """{"IsActive": true, "Status": 1}""");

        var active = await TenantPartitions.ActiveSlugsAsync(jobs.Store, Ct);

        await using var session = jobs.Store.QuerySession();
        var loaded = await session.Query<Tenant>().ToListAsync(Ct);
        active.Should().BeEquivalentTo(loaded.Where(t => t.Status == TenantStatus.Active).Select(t => t.Slug));
        active.Should().BeEquivalentTo("on-status-0", "neither");
    }

    [Fact]
    public async Task With_enforcement_on_erased_tenants_are_left_out_of_the_registry_list()
    {
        var jobs = new TenantJobs(await EnforcedDatabaseHost.BuildAsync(
            _fixture.ConnectionString, Ct, modules => modules.Discover = false));
        await SeedAsync(jobs);

        var listed = await TenantPartitions.ListAsync(jobs.Store, jobs.Configuration, PartitionsSql, Ct);

        listed.Should().BeEquivalentTo(
            StorageConstants.DefaultTenantId, "kept", "suspended", "archived", "no-status");
    }

    private static async Task SeedAsync(TenantJobs jobs)
    {
        await jobs.TenantAsync("kept");
        await jobs.TenantAsync("suspended", TenantStatus.Suspended);
        await jobs.TenantAsync("archived", TenantStatus.Archived);
        await jobs.TenantAsync("no-status");
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        await using (var session = jobs.Store.LightweightSession())
        {
            session.Store(new Tenant
            {
                Id = Guid.NewGuid(), Slug = "erasing", Name = "erasing", Status = TenantStatus.Suspended,
                Erasure = new TenantErasure(),
            });
            await session.SaveChangesAsync(Ct);
        }

        foreach (var partition in new[]
        {
            "kept", "suspended", "archived", "no-status", "erased", "erasing", "unregistered", StorageConstants.DefaultTenantId,
        })
        {
            await jobs.StoreAsync(partition, TenantJobs.Run());
        }
    }

    /// <summary>A tenant document holding these status fields and no others.</summary>
    private static async Task StoredAsync(TenantJobs jobs, string slug, string fields)
    {
        await jobs.TenantAsync(slug);
        await using var connection = jobs.Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "update public.mt_doc_tenants set data = (data - 'Status' - 'IsActive') || @fields::jsonb "
            + "where data ->> 'Slug' = @slug", connection);
        command.Parameters.AddWithValue("fields", fields);
        command.Parameters.AddWithValue("slug", slug);
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);
    }

    /// <summary>A tenant document as one stored before tenants had a status.</summary>
    private static async Task WithoutStatusAsync(TenantJobs jobs, string slug)
    {
        await using var connection = jobs.Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "update public.mt_doc_tenants set data = data - 'Status' - 'Erasure' where data ->> 'Slug' = @slug", connection);
        command.Parameters.AddWithValue("slug", slug);
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);
    }

    private async Task<TenantJobs> JobsAsync(TenancyMode mode)
    {
        var host = mode == TenancyMode.Multi
            ? _multi ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode)
            : _single ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct, mode);
        var jobs = new TenantJobs(host);
        await jobs.ResetAsync();
        return jobs;
    }
}
