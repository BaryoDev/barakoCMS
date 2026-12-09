using System.Globalization;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// A run the workflow runner claimed before a tenant was erased writes nothing into the tenant after the
/// erase: the run it would record against is gone, and the recording looks it up first.
/// </summary>
/// <remarks>
/// The runner is the one visitor with work in flight across the erase, so it stands for the rest. The
/// others (the outbox sender, the build hook sweep, the retention sweep, the job storage and the async
/// projection) take their tenants from the same partition lists, which skip a tenant whose erase has
/// started, and that is tested in <c>TenantEraseTests</c>.
/// </remarks>
[Collection("Integration2")]
public class TenantEraseInFlightTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly WorkflowStopHarness _harness;

    public TenantEraseInFlightTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _harness = new WorkflowStopHarness(fixture);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    [Fact]
    public async Task A_run_claimed_before_an_erase_writes_nothing_after_it()
    {
        await _harness.WithHostedRunnerPausedAsync(async () =>
        {
            var tenant = $"flight-{Guid.NewGuid():N}"[..22];
            var group = Guid.NewGuid().ToString("N");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gauge = new SlowRunnerAction.Gauge { OnEnter = () => started.TrySetResult() };
            SlowRunnerAction.Groups[group] = gauge;

            await using (var shared = Store.LightweightSession())
            {
                shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = tenant, Name = tenant });
                await shared.SaveChangesAsync(Ct);
            }

            await SeedRunAsync(tenant, group);

            // Every pass claims the due work of every tenant, so a bound of 20 takes ours with the rest.
            var runner = _harness.NewRunner(20);
            var pass = Task.Run(() => runner.RunOnceAsync(Ct), Ct);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

            await using (var off = Store.LightweightSession())
            {
                var row = await off.Query<Tenant>().SingleAsync(t => t.Slug == tenant, Ct);
                row.Status = TenantStatus.Suspended;
                off.Store(row);
                await off.SaveChangesAsync(Ct);
            }

            var eraser = ActivatorUtilities.CreateInstance<TenantEraser>(_fixture.Services);
            var outcome = await eraser.EraseAsync(tenant, Guid.NewGuid(), "in-flight-test", new TenantEraseLimits(50, 10_000), Ct);

            outcome.Kind.Should().Be(TenantEraseKind.Erased);
            gauge.InFlight.Should().Be(1, "the erase finished while the claimed run was still running");

            await pass;
            gauge.InFlight.Should().Be(0);

            var counted = await _fixture.Services.GetRequiredService<TenantDocumentWalker>().CountAsync(tenant, Ct);
            counted.Counts.Should().NotBeEmpty();
            counted.Counts.Where(c => c.DocumentType != typeof(Tenant) && c.Rows != 0)
                .Should().BeEmpty("the run's outcome, its outbox rows and its events had nowhere to go");
        });
    }

    private async Task SeedRunAsync(string tenant, string group)
    {
        var contentId = Guid.NewGuid();
        await using var session = Store.LightweightSession(tenant);
        session.Store(new Content
        {
            Id = contentId,
            ContentType = "article",
            Status = ContentStatus.Published,
            Data = new Dictionary<string, object>(),
        });

        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            WorkflowName = "InFlight",
            ContentId = contentId,
            ContentType = "article",
            TriggerEvent = "Published",
            TriggeringEventSequence = 1,
        };
        var attempt = new WorkflowActionAttempt
        {
            ActionType = SlowRunnerAction.ActionType,
            Ordinal = 0,
            IdempotencyKey = $"{run.Id:N}-0",
            Parameters = new Dictionary<string, string>
            {
                [SlowRunnerAction.GroupParameter] = group,
                [SlowRunnerAction.DelayParameter] = 6000.ToString(CultureInfo.InvariantCulture),
            },
        };
        run.Actions.Add(attempt);
        run.Recompute();
        session.Store(run);
        await session.SaveChangesAsync(Ct);
    }
}
