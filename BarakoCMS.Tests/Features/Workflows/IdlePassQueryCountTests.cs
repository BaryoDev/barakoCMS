using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>How many database commands one idle pass of each job sends, at 2 tenants and at more.</summary>
[Collection("Integration1")]
public class IdlePassQueryCountTests
{
    private readonly IntegrationTestFixture _fixture;

    public IdlePassQueryCountTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplication? _host;

    [Fact]
    public async Task An_idle_workflow_runner_pass_sends_the_same_commands_at_2_and_40_tenants()
    {
        var (few, many) = await CountAsync(async jobs =>
        {
            var runner = jobs.Runner();
            return await DatabaseCommandCounter.RecordAsync(async () => (await runner.RunOnceAsync(Ct)).Should().BeFalse());
        });

        many.Should().Be(few);
    }

    [Fact]
    public async Task An_idle_backlog_count_sends_the_same_commands_at_2_and_40_tenants()
    {
        var (few, many) = await CountAsync(async jobs =>
        {
            var runner = jobs.Runner();
            await runner.RunOnceAsync(Ct);
            return await DatabaseCommandCounter.RecordAsync(async () => (await runner.MeasureBacklogAsync(Ct)).Should().BeTrue());
        });

        many.Should().Be(few);
    }

    [Fact]
    public async Task An_idle_outbox_pass_sends_the_same_commands_at_2_and_40_tenants()
    {
        var (few, many) = await CountAsync(jobs => DatabaseCommandCounter.RecordAsync(
            async () => (await jobs.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct)).Should().Be(0)));

        many.Should().Be(few);
    }

    [Fact]
    public async Task An_idle_build_hook_sweep_sends_the_same_commands_at_2_and_40_tenants()
    {
        var (few, many) = await CountAsync(jobs => DatabaseCommandCounter.RecordAsync(
            async () => (await jobs.BuildHooks().SweepAllTenantsAsync(Ct)).Should().Be(0)));

        many.Should().Be(few);
    }

    [Fact]
    public async Task The_tenant_list_sends_the_same_commands_at_2_and_100_tenants()
    {
        var (few, many) = await CountAsync(
            jobs => DatabaseCommandCounter.RecordAsync(() => barakoCMS.Infrastructure.Multitenancy.TenantPartitions.ListAsync(
                jobs.Store, jobs.Configuration, "select distinct tenant_id from public.mt_doc_workflow_runs", Ct)),
            tenants: 100);

        many.Should().Be(few);
    }

    private async Task<(int Few, int Many)> CountAsync(
        Func<TenantJobs, Task<IReadOnlyList<string>>> pass, int tenants = 40)
    {
        var jobs = new TenantJobs(_host ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct));
        await jobs.ResetAsync();

        for (var i = 0; i < 2; i++)
        {
            await jobs.IdleTenantAsync($"idle-{i:000}");
        }

        var few = await pass(jobs);

        for (var i = 2; i < tenants; i++)
        {
            await jobs.IdleTenantAsync($"idle-{i:000}");
        }

        var many = await pass(jobs);

        few.Should().NotBeEmpty("a pass that sends nothing was not counted");
        return (few.Count, many.Count);
    }
}
