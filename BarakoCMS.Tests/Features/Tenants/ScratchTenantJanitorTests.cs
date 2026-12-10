using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The janitor finishes what a run left, only for a slug that is scratch and in the ledger, only when the run's
/// lease has passed or it was marked for cleaning, and one bad row does not stop the pass.
/// </summary>
/// <remarks>On the serial list: a pass reads the whole ledger, which a parallel class's runs also write.</remarks>
[Collection("IntegrationSerial")]
public class ScratchTenantJanitorTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ScratchTenantJanitorTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public async ValueTask InitializeAsync()
    {
        await using var session = Store.LightweightSession();
        session.DeleteWhere<ScratchRun>(_ => true);
        await session.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await ScratchSeed.ForgetAsync(Store, _slugs);
        await using var session = Store.LightweightSession();
        session.DeleteWhere<ScratchRun>(_ => true);
        await session.SaveChangesAsync();
    }

    private ScratchTenantJanitor NewJanitor(int batch = 5, Func<string, CancellationToken, Task>? afterBatch = null)
    {
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services);
        cleaner.AfterBatch = afterBatch;
        return new ScratchTenantJanitor(Store, cleaner, new ScratchOptions(4, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), batch),
            TimeProvider.System, NullLogger<ScratchTenantJanitor>.Instance);
    }

    private async Task<string> LeftBehindAsync(DateTimeOffset lease, ScratchRunState state = ScratchRunState.Running, int scale = 2)
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.WriteAsync(Store, slug, scale, Ct);
        await ScratchSeed.LedgerAsync(Store, slug, $"real-{Guid.NewGuid():N}"[..14], lease, state, Ct);
        return slug;
    }

    private static DateTimeOffset Past => DateTimeOffset.UtcNow.AddMinutes(-2);

    private static DateTimeOffset Future => DateTimeOffset.UtcNow.AddMinutes(10);

    [Fact]
    public async Task With_no_scratch_run_a_pass_reads_an_empty_ledger_and_does_nothing()
    {
        var pass = await NewJanitor().PassAsync(Ct);

        pass.Should().Be(new ScratchJanitorPass(0, 0, 0, 0, 0, 0));
    }

    [Fact]
    public async Task A_row_past_its_lease_is_cleaned_with_its_ledger_row_and_every_source_counts_zero()
    {
        var slug = await LeftBehindAsync(Past, scale: 3);
        await ScratchSeed.ShouldHoldRowsInEverySourceAsync(_fixture.Services, slug, Ct);

        var pass = await NewJanitor().PassAsync(Ct);

        pass.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_whose_lease_has_not_passed_is_left_alone()
    {
        var slug = await LeftBehindAsync(Future);
        var before = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);

        var pass = await NewJanitor().PassAsync(Ct);

        pass.Examined.Should().Be(0, "a live run is not the janitor's");
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(before);
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_row_marked_for_cleaning_is_cleaned_before_its_lease_runs_out()
    {
        var slug = await LeftBehindAsync(Future, ScratchRunState.Cleaning);

        var pass = await NewJanitor().PassAsync(Ct);

        pass.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_row_whose_lease_another_session_holds_is_skipped_and_cleaned_on_the_next_pass()
    {
        var slug = await LeftBehindAsync(Past);
        var before = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);
        var lease = await AdvisoryLease.AcquireAsync(Store, ScratchLocks.ForSlug(slug), Ct);
        lease.Should().NotBeNull();

        var held = await NewJanitor().PassAsync(Ct);
        var rowsWhileHeld = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);
        await lease!.DisposeAsync();
        var free = await NewJanitor().PassAsync(Ct);

        held.Skipped.Should().Be(1);
        rowsWhileHeld.Should().Be(before, "a run holding the lease is not cleaned under");
        free.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_pass_cleans_at_most_the_batch_and_the_rest_wait_for_the_next_pass()
    {
        for (var i = 0; i < 4; i++)
        {
            await LeftBehindAsync(Past, scale: 1);
        }

        var first = await NewJanitor(batch: 3).PassAsync(Ct);
        var second = await NewJanitor(batch: 3).PassAsync(Ct);

        first.Examined.Should().Be(3);
        first.Cleaned.Should().Be(3);
        second.Cleaned.Should().Be(1);
    }

    [Fact]
    public async Task A_ledger_row_with_a_slug_that_is_not_scratch_is_refused_and_the_tenants_rows_are_untouched()
    {
        var real = $"real-{Guid.NewGuid():N}"[..16];
        var lookalike = $"acme-{ScratchTenants.Prefix}{Guid.NewGuid():N}"[..30];
        foreach (var slug in new[] { real, lookalike })
        {
            _slugs.Add(slug);
            await ScratchSeed.WriteAsync(Store, slug, 2, Ct);
            await ScratchSeed.LedgerAsync(Store, slug, real, Past, ScratchRunState.Running, Ct);
        }

        var before = new[] { await ScratchSeed.TotalAsync(_fixture.Services, Store, real, Ct), await ScratchSeed.TotalAsync(_fixture.Services, Store, lookalike, Ct) };

        var pass = await NewJanitor().PassAsync(Ct);

        pass.Refused.Should().Be(2);
        pass.Cleaned.Should().Be(0);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, real, Ct)).Should().Be(before[0], "a ledger row cannot make a real tenant's rows go");
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, lookalike, Ct)).Should().Be(before[1], "a prefix that is not at the start is not scratch");
        (await ScratchSeed.LedgerRowsAsync(Store, real, Ct)).Should().BeEmpty("the bad row is dropped so it is not read again");
    }

    [Fact]
    public async Task A_registered_tenant_that_holds_the_prefix_is_never_cleaned_by_the_janitor()
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.WriteAsync(Store, slug, 2, Ct);
        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = TenantStatus.Active });
            await shared.SaveChangesAsync(Ct);
        }

        await ScratchSeed.LedgerAsync(Store, slug, "someone-else", Past, ScratchRunState.Running, Ct);
        var before = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);

        var pass = await NewJanitor().PassAsync(Ct);

        pass.Refused.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(before);
        await using var query = Store.QuerySession();
        (await query.Query<Tenant>().AnyAsync(t => t.Slug == slug, Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task One_row_that_fails_does_not_stop_the_rest_of_the_pass()
    {
        var bad = await LeftBehindAsync(Past.AddMinutes(-5));
        var good = await LeftBehindAsync(Past);

        var pass = await NewJanitor(afterBatch: (slug, _) =>
            slug == bad ? throw new IOException("this one breaks") : Task.CompletedTask).PassAsync(Ct);

        pass.Failed.Should().Be(1);
        pass.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, good, Ct)).Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, bad, Ct)).Should().HaveCount(1, "the row that failed stays for the next pass");
    }

    [Fact]
    public async Task A_failed_tick_is_logged_and_does_not_end_the_loop()
    {
        var broken = Substitute.For<IDocumentStore>();
        broken.QuerySession().Returns(_ => throw new InvalidOperationException("the database is away"));
        var janitor = new ScratchTenantJanitor(broken, null!, new ScratchOptions(1, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5),
            TimeProvider.System, NullLogger<ScratchTenantJanitor>.Instance);

        var act = async () => await janitor.TickAsync(Ct);

        await act.Should().NotThrowAsync("the next tick is another try");
    }

    [Fact]
    public async Task The_loop_does_a_pass_at_start_and_stops_when_the_host_stops()
    {
        await LeftBehindAsync(Past);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var janitor = NewJanitor(afterBatch: (_, _) =>
        {
            started.TrySetResult();
            return Task.CompletedTask;
        });

        await janitor.StartAsync(Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var stop = async () => await janitor.StopAsync(Ct);

        await stop.Should().NotThrowAsync();
        janitor.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("a stop is not a failure");
    }
}
