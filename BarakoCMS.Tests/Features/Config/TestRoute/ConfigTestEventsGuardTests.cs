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
/// The code that raises the events of a case and reads what it left refuses a scope that is not a scratch tenant's, by its
/// slug and by the tenant its session names, before it writes or reads anything.
/// </summary>
/// <remarks>The class makes scratch tenants through the host, and so is on the serial list with the other route classes.</remarks>
[Collection("IntegrationSerial")]
public class ConfigTestEventsGuardTests
{
    private readonly IntegrationTestFixture _fixture;

    public ConfigTestEventsGuardTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("transition", true)]
    [InlineData("transition", false)]
    [InlineData("schedule", true)]
    [InlineData("schedule", false)]
    [InlineData("effects", true)]
    [InlineData("effects", false)]
    [InlineData("copy", true)]
    [InlineData("copy", false)]
    [InlineData("fresh", true)]
    [InlineData("fresh", false)]
    public async Task A_scope_that_is_not_a_scratch_tenants_is_refused_before_an_event_is_raised_or_an_outcome_read(string work, bool realSlugOnScratchSession)
    {
        await using var host = new ConfigTestHost(_fixture);
        var (tenant, _) = await host.TenantAsync();

        // One scope names the real tenant in its session and carries a slug that looks like a scratch one. The other has a
        // scratch session and carries the real tenant's slug. Either way, one of the two checks has to refuse it.
        var scratchSlug = ScratchTenants.NewSlug();
        using var scope = host.Host.Services.CreateScopeForTenant(realSlugOnScratchSession ? scratchSlug : tenant);
        var wrong = new ScratchScope(realSlugOnScratchSession ? tenant : scratchSlug, scope.ServiceProvider);
        var configuration = host.Host.Services.GetRequiredService<IConfiguration>();
        var ids = new Dictionary<string, Guid> { ["a"] = Guid.NewGuid() };
        var transition = new TestCaseWhen { Event = "transition", Entry = "a", Transition = "Pay" };
        var schedule = new TestCaseWhen { Event = "schedule", Now = "2026-12-09T10:00:00Z" };

        Func<Task> call = work switch
        {
            "transition" => () => ConfigTestEvents.TransitionAsync(wrong, transition, ids, Ct),
            "schedule" => () => ConfigTestEvents.ScheduleAsync(wrong, schedule, configuration, Ct),
            "effects" => () => ConfigTestEffects.ReadAsync(wrong, ids, [], Ct),
            "copy" => () => ConfigTestQueries.CopyAsync(wrong, [], Ct),
            _ => () => ConfigTestEntries.ReadFreshAsync(wrong, ids["a"], Ct),
        };

        await call.Should().ThrowAsync<InvalidOperationException>();
        (await host.Callers.InTenantAsync(tenant, s => s.Query<WorkflowRun>().CountAsync(Ct))).Should().Be(0, "no run was queued for the real tenant");
        (await host.Callers.InTenantAsync(scratchSlug, s => s.Query<WorkflowRun>().CountAsync(Ct))).Should().Be(0, "no run was queued under the scratch slug either");
    }
}
