using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    private WebApplicationFactory<Program>? _late;

    public async ValueTask DisposeAsync()
    {
        _late?.Dispose();
        await ScratchSeed.ForgetAsync(Store, _slugs);
        await using var session = Store.LightweightSession();
        session.DeleteWhere<ScratchRun>(_ => true);
        await session.SaveChangesAsync();
    }

    private ScratchTenantJanitor NewJanitor(
        int batch = 5, Func<string, CancellationToken, Task>? afterBatch = null, ILogger<ScratchTenantJanitor>? logger = null,
        int stuckAfter = 5, bool late = false, ScratchCleaner? cleaner = null, ScratchMetrics? metrics = null)
    {
        cleaner ??= late
            ? ActivatorUtilities.CreateInstance<ScratchCleaner>((_late ??= LateRowCleanup.HostOf(_fixture)).Services)
            : ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services);
        cleaner.AfterBatch = afterBatch;
        return new ScratchTenantJanitor(
            Store, cleaner, new ScratchOptions(4, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), batch, stuckAfter),
            TimeProvider.System, logger ?? NullLogger<ScratchTenantJanitor>.Instance, metrics);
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
        var lookalike = $"cfgtest-{Guid.NewGuid():N}"[..28];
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
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, lookalike, Ct)).Should().Be(before[1], "the same text with a hyphen is a handle, not a scratch slug");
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
        (await ScratchSeed.LedgerRowsAsync(Store, bad, Ct)).Should().ContainSingle("the row that failed stays for the next pass")
            .Which.FailedPasses.Should().Be(1, "a pass that threw is counted on the row like one that left rows");
    }

    [Fact]
    public void The_host_under_test_runs_its_janitor_once_a_day_so_it_does_not_race_these_tests()
    {
        _fixture.Services.GetRequiredService<ScratchOptions>().JanitorInterval.Should().Be(TimeSpan.FromDays(1));
        var derived = _fixture.WithSettings(new Dictionary<string, string?> { ["Delivery:Events:Enabled"] = "true" });
        derived.Services.GetRequiredService<ScratchOptions>().JanitorInterval.Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public async Task A_row_the_pass_could_not_finish_stays_marked_is_counted_and_is_finished_by_the_next_pass()
    {
        var slug = await LeftBehindAsync(Past);
        LateRowCleanup.Adds[slug] = 1;
        var janitor = NewJanitor(late: true);

        var first = await janitor.PassAsync(Ct);
        var row = (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().ContainSingle("an incomplete clean up keeps its ledger row").Which;
        var second = await janitor.PassAsync(Ct);

        first.Left.Should().Be(1);
        first.Cleaned.Should().Be(0);
        row.FailedPasses.Should().Be(1);
        second.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_row_that_never_cleans_logs_its_slug_and_sources_each_pass_and_one_error_at_the_bound_and_never_a_row_s_contents()
    {
        var slug = await LeftBehindAsync(Past);
        LateRowCleanup.Adds[slug] = -1;
        var logger = new ListLogger<ScratchTenantJanitor>();
        var janitor = NewJanitor(late: true, logger: logger, stuckAfter: 2);

        for (var i = 0; i < 4; i++)
        {
            await janitor.PassAsync(Ct);
        }

        var entries = logger.Entries.ToList();
        entries.Where(e => e.Level == LogLevel.Warning).Should().HaveCount(4, "every pass says what is left")
            .And.OnlyContain(e => e.Message.Contains(slug) && e.Message.Contains(typeof(Content).FullName!));
        entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle("one error, when the count reaches the bound, and not again")
            .Which.Message.Should().Contain(slug).And.Contain("2 janitor passes").And.Contain(typeof(Content).FullName!);
        entries.Should().OnlyContain(e => !e.Message.Contains("row-contents-that-must-not-be-logged"));
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().ContainSingle().Which.FailedPasses.Should().Be(4);
    }

    [Fact]
    public async Task A_row_that_has_not_failed_a_pass_is_tried_first_however_many_stuck_rows_come_before_it_in_lease_order()
    {
        var oldest = TimeSpan.FromMinutes(30);
        var stuck = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var row = await ScratchSeed.LedgerAsync(
                Store, ScratchTenants.NewSlug(), RealHandleOf(), DateTimeOffset.UtcNow - oldest + TimeSpan.FromMinutes(i), ScratchRunState.Cleaning, Ct, failedPasses: 5);
            _slugs.Add(row.Slug);
            stuck.Add(row.Slug);
        }

        var fresh = await ScratchSeed.LedgerAsync(
            Store, ScratchTenants.NewSlug(), RealHandleOf(), DateTimeOffset.UtcNow.AddMinutes(-1), ScratchRunState.Cleaning, Ct);
        _slugs.Add(fresh.Slug);

        var pass = await NewJanitor(batch: 2).PassAsync(Ct);

        pass.Examined.Should().Be(2);
        (await ScratchSeed.LedgerRowsAsync(Store, fresh.Slug, Ct)).Should().BeEmpty("the row that had not failed a pass was tried, though two stuck rows are older");
        (await Task.WhenAll(stuck.Select(s => ScratchSeed.LedgerRowsAsync(Store, s, Ct)))).Sum(r => r.Count)
            .Should().Be(1, "the other place in the batch went to the older stuck row");
    }

    private static string RealHandleOf() => $"real-{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task The_gauges_count_every_ledger_row_and_the_rows_at_or_past_the_bound_as_stuck()
    {
        var metrics = new ScratchMetrics(Prometheus.Metrics.NewCustomRegistry());
        foreach (var failed in new[] { 0, 4, 5, 9 })
        {
            // A lease still to run and no state to clean, so the pass leaves the row as it is and only the gauges read it.
            await ScratchSeed.LedgerAsync(Store, ScratchTenants.NewSlug(), RealHandle(), Future, ScratchRunState.Running, Ct, failed);
        }

        await NewJanitor(stuckAfter: 5, metrics: metrics).TickAsync(Ct);

        metrics.Runs.Value.Should().Be(4, "one for each row of the ledger");
        metrics.Stuck.Value.Should().Be(2, "the rows at 5 and 9 passes, and not the one at 4");
    }

    [Fact]
    public async Task The_gauges_follow_the_ledger_when_a_row_is_cleaned()
    {
        var metrics = new ScratchMetrics(Prometheus.Metrics.NewCustomRegistry());
        await LeftBehindAsync(Past);
        await ScratchSeed.LedgerAsync(Store, ScratchTenants.NewSlug(), RealHandle(), Future, ScratchRunState.Running, Ct, 5);

        await NewJanitor(stuckAfter: 5, metrics: metrics).TickAsync(Ct);

        metrics.Runs.Value.Should().Be(1, "the row past its lease was cleaned before the ledger was read");
        metrics.Stuck.Value.Should().Be(1);
    }

    private static string RealHandle() => $"real-{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task On_a_host_with_a_place_the_inventory_cannot_see_a_row_is_never_deleted_as_cleaned()
    {
        var slug = await LeftBehindAsync(Past, scale: 1);
        var walker = new TenantDocumentWalker(
            Store, _fixture.Services.GetRequiredService<TenantDocumentCatalog>(),
            _fixture.Services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>(), new SkippedModuleLibraries(["probe-library"]));
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services, walker);

        var pass = await NewJanitor(cleaner: cleaner).PassAsync(Ct);

        pass.Left.Should().Be(1);
        pass.Cleaned.Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().HaveCount(1);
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
    public async Task A_missing_ledger_table_is_logged_as_an_error_once_and_then_quietly()
    {
        var broken = Substitute.For<IDocumentStore>();
        broken.QuerySession().Returns(_ => throw new Npgsql.PostgresException("relation does not exist", "ERROR", "ERROR", "42P01"));
        var logger = new ListLogger<ScratchTenantJanitor>();
        var janitor = new ScratchTenantJanitor(broken, null!, new ScratchOptions(1, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5), TimeProvider.System, logger);

        await janitor.TickAsync(Ct);
        await janitor.TickAsync(Ct);
        await janitor.TickAsync(Ct);

        logger.Entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle("a table the migration has not made fails every pass the same way");
    }

    [Fact]
    public async Task A_row_written_before_erasure_mode_became_none_is_still_cleaned_under_that_mode()
    {
        var slug = await LeftBehindAsync(Past, scale: 2);
        using var none = _fixture.WithWebHostBuilder(b =>
        {
            b.UseSetting("Erasure:Mode", "None");
            b.UseSetting("Erasure:AcknowledgeNoErasure", "true");
            b.ConfigureTestServices(ScratchSeed.WithoutJanitor);
        });
        none.Services.GetRequiredService<ErasureOptions>().Mode.Should().Be(ErasureMode.None, "the host under test runs the mode");
        var janitor = NewJanitor(cleaner: ActivatorUtilities.CreateInstance<ScratchCleaner>(none.Services));

        var pass = await janitor.PassAsync(Ct);

        pass.Cleaned.Should().Be(1, "the clean up does not read the mode: what a run wrote before it changed is still removed");
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().BeEmpty();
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
