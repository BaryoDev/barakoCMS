using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Config.TestRoute;

/// <summary>
/// The code that saves and reads the entries of a case refuses a scope that is not a scratch tenant's, by its slug and by
/// the tenant its session names, before it writes or reads anything.
/// </summary>
/// <remarks>The class makes scratch tenants through the host, and so is on the serial list with the other route classes.</remarks>
[Collection("IntegrationSerial")]
public class ConfigTestEntriesGuardTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestEntriesGuardTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("seed", true)]
    [InlineData("seed", false)]
    [InlineData("save", true)]
    [InlineData("save", false)]
    [InlineData("update", true)]
    [InlineData("update", false)]
    [InlineData("read", true)]
    [InlineData("read", false)]
    public async Task A_scope_that_is_not_a_scratch_tenants_is_refused_before_anything_is_written_or_read(string work, bool realSlugOnScratchSession)
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, _) = await host.TenantAsync();

        // One scope names the real tenant in its session and carries a slug that looks like a scratch one. The other has a
        // scratch session and carries the real tenant's slug. Either way, one of the two checks has to refuse it.
        var scratchSlug = ScratchTenants.NewSlug();
        using var scope = host.Host.Services.CreateScopeForTenant(realSlugOnScratchSession ? scratchSlug : tenant);
        var wrong = new ScratchScope(realSlugOnScratchSession ? tenant : scratchSlug, scope.ServiceProvider);
        var limits = ConfigTestOptions.From(host.Host.Services.GetRequiredService<IConfiguration>());
        var given = new TestCaseGiven { Entries = [new TestCaseEntry { Ref = "a", Type = "ticket", Data = new() { ["Title"] = "x" } }] };

        Func<Task> call = work switch
        {
            "seed" => () => ConfigTestEntries.SeedAsync(wrong, given, limits, Ct),
            "save" => () => ConfigTestEntries.SaveAsync(wrong, "ticket", null, ContentStatus.Draft, Ct),
            "update" => () => ConfigTestEntries.UpdateAsync(wrong, Guid.NewGuid(), null, Ct),
            _ => () => ConfigTestEntries.OutcomesAsync(wrong, new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() }, Ct),
        };

        await call.Should().ThrowAsync<InvalidOperationException>();
        (await host.Callers.InTenantAsync(tenant, s => s.Query<Content>().CountAsync(Ct))).Should().Be(0, "nothing was written to the real tenant");
        (await host.Callers.InTenantAsync(scratchSlug, s => s.Query<Content>().CountAsync(Ct))).Should().Be(0, "nothing was written under the scratch slug either");
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("nothing", false)]
    [InlineData("too many", true)]
    [InlineData("too many", false)]
    public async Task A_seed_that_would_save_nothing_still_refuses_a_scope_that_is_not_a_scratch_tenants(string given, bool realSlugOnScratchSession)
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, _) = await host.TenantAsync();
        var scratchSlug = ScratchTenants.NewSlug();
        using var scope = host.Host.Services.CreateScopeForTenant(realSlugOnScratchSession ? scratchSlug : tenant);
        var wrong = new ScratchScope(realSlugOnScratchSession ? tenant : scratchSlug, scope.ServiceProvider);
        var limits = ConfigTestOptions.From(host.Host.Services.GetRequiredService<IConfiguration>());

        // With no entries, or more than the cap, the seed returns before it saves anything, so the checks of the save and
        // update do not run. Only the guard at the top of the seed can refuse.
        var entries = given == "nothing"
            ? []
            : Enumerable.Range(0, limits.MaxEntriesPerCase + 1)
                .Select(i => new TestCaseEntry { Ref = $"e{i}", Type = "ticket", Data = new() { ["Title"] = "x" } }).ToList();

        var call = () => ConfigTestEntries.SeedAsync(wrong, new TestCaseGiven { Entries = entries }, limits, Ct);

        await call.Should().ThrowAsync<InvalidOperationException>();
    }
}
