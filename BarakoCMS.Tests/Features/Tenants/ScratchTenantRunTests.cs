using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A scratch run writes its ledger row first, works under a slug of its own and removes everything under it
/// however it ends, and no run of a real tenant's can touch that tenant's rows.
/// </summary>
/// <remarks>
/// The ledger and the admission cap are deployment wide, so the class is on the serial list: a parallel class
/// that started a run would fill the cap.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchTenantRunTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ScratchTenantRunTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private WebApplicationFactory<Program>? _late;
    private WebApplicationFactory<Program>? _files;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IntegrationTestFixture, WebApplicationFactory<Program>> SendersHosts = new();
    private static readonly object SendersGate = new();

    /// <summary>
    /// The fixture's host with its recording email service registered as a scoped one, which the swap can wrap. The
    /// fixture registers it as a singleton, so a run on the fixture's own host is refused, as it is on any host that
    /// does. One host serves every test of the fixture, and the fixture disposes it with the hosts derived from it.
    /// </summary>
    private WebApplicationFactory<Program> Senders
    {
        get
        {
            lock (SendersGate)
            {
                return SendersHosts.GetValue(_fixture, fixture => fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
                {
                    ScratchSeed.WithoutJanitor(services);
                    services.RemoveAll<IEmailService>();
                    services.AddScoped<IEmailService>(sp => sp.GetRequiredService<RecordingEmailService>());
                    OutboundCaptureSwap.Add(services);
                })));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _late?.Dispose();
        _files?.Dispose();
        await ScratchSeed.ForgetAsync(Store, _slugs);
        await using var session = Store.LightweightSession();
        session.DeleteWhere<ScratchRun>(_ => true);
        await session.SaveChangesAsync();
    }

    private static string RealHandle() => $"real-{Guid.NewGuid():N}"[..16];

    private ScratchCleaner NewCleaner(Func<string, CancellationToken, Task>? afterBatch = null)
    {
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services);
        cleaner.AfterBatch = afterBatch;
        return cleaner;
    }

    /// <summary>A cleaner of a host that also registers <see cref="LateRowCleanup"/>, which can leave a row after the drain.</summary>
    private ScratchCleaner LateCleaner() =>
        ActivatorUtilities.CreateInstance<ScratchCleaner>((_late ??= LateRowCleanup.HostOf(_fixture)).Services);

    private ScratchTenantRun NewRun(
        ScratchCleaner? cleaner = null, int maxRunning = 4, int runSeconds = 60, ErasureOptions? erasure = null, IConfiguration? configuration = null) =>
        new(Store, Senders.Services, cleaner ?? NewCleaner(),
            new ScratchOptions(maxRunning, TimeSpan.FromSeconds(runSeconds), TimeSpan.FromHours(1), 5),
            erasure ?? new ErasureOptions(), TimeProvider.System, NullLogger<ScratchTenantRun>.Instance, configuration);

    /// <summary>The file store a test registered for a slug, in the host <see cref="FilesCleaner"/> builds. Any other slug has none.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SpyFiles> Spies = new();

    /// <summary>A cleaner of a host whose file store, for a slug, is the one in <see cref="Spies"/>.</summary>
    private ScratchCleaner FilesCleaner() =>
        ActivatorUtilities.CreateInstance<ScratchCleaner>((_files ??= _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddScoped<IFileStore>(sp =>
                Spies.TryGetValue(sp.GetRequiredService<TenantContext>().Slug, out var spy) ? spy : new NoFileStore());
        }))).Services);

    private sealed class SpyFiles(bool canErase, Func<IReadOnlyCollection<Guid>, FileEraseResult> erase) : IFileStore
    {
        /// <summary>The ids each call was told to skip, in call order.</summary>
        public List<Guid[]> Calls { get; } = [];

        public bool CanEraseAll => canErase;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default)
        {
            lock (Calls)
            {
                Calls.Add([.. skip]);
            }

            return Task.FromResult(erase(skip));
        }
    }

    private static IConfiguration RefuseBehindPooler() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [AdvisoryLease.RefuseBehindPoolerKey] = "true" })
        .Build();

    private async Task<string> WriteAsync(ScratchScope scope, int scale)
    {
        _slugs.Add(scope.Slug);
        await ScratchSeed.WriteAsync(Store, scope.Slug, scale, Ct);
        return scope.Slug;
    }

    [Fact]
    public async Task The_ledger_row_is_committed_before_anything_is_written_under_the_slug()
    {
        var run = NewRun();
        IReadOnlyList<ScratchRun>? seen = null;
        long rowsAtStart = -1;

        var result = await run.RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            seen = await ScratchSeed.LedgerRowsAsync(Store, scope.Slug, ct);
            rowsAtStart = await ScratchSeed.TotalAsync(_fixture.Services, Store, scope.Slug, ct);
            return scope.Slug;
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Admitted);
        seen.Should().ContainSingle("the row is visible to another session before the delegate runs, so it is committed")
            .Which.State.Should().Be(ScratchRunState.Running);
        rowsAtStart.Should().Be(0, "nothing is under the slug until the row is in");
        ScratchTenants.IsScratch(result.Value).Should().BeTrue();
    }

    [Fact]
    public async Task A_run_that_succeeds_leaves_no_row_under_its_slug_and_no_ledger_row()
    {
        var result = await NewRun().RunAsync(RealHandle(), null, async (scope, _) =>
        {
            await WriteAsync(scope, 3);
            await ScratchSeed.ShouldHoldRowsInEverySourceAsync(_fixture.Services, scope.Slug, Ct);
            return scope.Slug;
        }, Ct);

        result.Cleaned.Should().BeTrue();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, result.Value!, Ct)).Should().Be(0, "every source counts zero");
        (await ScratchSeed.LedgerRowsAsync(Store, result.Value!, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_throws_is_cleaned_and_the_throw_reaches_the_caller()
    {
        string? slug = null;

        var act = async () => await NewRun().RunAsync<int>(RealHandle(), null, async (scope, _) =>
        {
            slug = await WriteAsync(scope, 2);
            throw new InvalidOperationException("the run broke");
        }, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("the run broke");
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct)).Should().Be(0);
        (await ScratchSeed.LedgerRowsAsync(Store, slug!, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_is_cancelled_is_cleaned_with_a_token_that_is_not_the_callers()
    {
        using var cancel = new CancellationTokenSource();
        string? slug = null;

        var act = async () => await NewRun().RunAsync<int>(RealHandle(), null, async (scope, ct) =>
        {
            slug = await WriteAsync(scope, 2);
            await cancel.CancelAsync();
            ct.ThrowIfCancellationRequested();
            return 1;
        }, cancel.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct)).Should().Be(0,
            "the clean up does not stop because the caller did");
        (await ScratchSeed.LedgerRowsAsync(Store, slug!, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_run_that_outlives_its_timeout_is_cancelled_and_cleaned()
    {
        string? slug = null;

        var act = async () => await NewRun(runSeconds: 1).RunAsync<int>(RealHandle(), null, async (scope, ct) =>
        {
            slug = await WriteAsync(scope, 1);
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return 1;
        }, Ct);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_crash_after_the_first_batch_is_finished_by_one_janitor_pass_once_the_lease_has_passed()
    {
        var thrown = false;
        var cleaner = NewCleaner((_, _) =>
        {
            if (!thrown)
            {
                thrown = true;
                throw new IOException("the host died after the first batch");
            }

            return Task.CompletedTask;
        });
        string? slug = null;

        var result = await NewRun(cleaner).RunAsync(RealHandle(), null, async (scope, _) =>
        {
            slug = await WriteAsync(scope, 3);
            return 1;
        }, Ct);

        result.Cleaned.Should().BeFalse("the clean up broke half way");
        var left = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct);
        left.Should().BeGreaterThan(0, "the first batch is all that was removed");
        var row = (await ScratchSeed.LedgerRowsAsync(Store, slug!, Ct)).Should().ContainSingle().Which;
        row.State.Should().Be(ScratchRunState.Cleaning, "the run marks what it could not finish, so the janitor does not wait for the lease");

        // What a dead host leaves: the row still reads Running, and its lease runs out.
        await using (var session = Store.LightweightSession())
        {
            row.State = ScratchRunState.Running;
            row.LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(-1);
            session.Store(row);
            await session.SaveChangesAsync(Ct);
        }

        var janitor = ActivatorUtilities.CreateInstance<ScratchTenantJanitor>(
            _fixture.Services, NewCleaner(), new ScratchOptions(1, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5));
        var pass = await janitor.PassAsync(Ct);

        pass.Cleaned.Should().Be(1);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct)).Should().Be(0, "every source counts zero");
        (await ScratchSeed.LedgerRowsAsync(Store, slug!, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_run_for_the_same_real_tenant_is_refused_while_the_first_is_in_the_ledger()
    {
        var real = RealHandle();
        var run = NewRun();
        ScratchRunResult<int>? second = null;

        await run.RunAsync(real, null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            second = await run.RunAsync(real, null, (_, _) => Task.FromResult(2), ct);
            return 1;
        }, Ct);

        second!.Admission.Should().Be(ScratchAdmission.TenantBusy);
        second.Value.Should().Be(0, "the delegate did not run");
    }

    [Fact]
    public async Task A_run_is_refused_when_the_ledger_already_holds_as_many_as_the_cap_allows()
    {
        var run = NewRun(maxRunning: 1);
        ScratchRunResult<int>? other = null;

        await run.RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            other = await run.RunAsync(RealHandle(), null, (_, _) => Task.FromResult(2), ct);
            return 1;
        }, Ct);

        other!.Admission.Should().Be(ScratchAdmission.DeploymentBusy);
        other.Value.Should().Be(0, "the delegate did not run");
    }

    [Fact]
    public async Task Two_requests_that_arrive_together_do_not_both_get_the_last_place()
    {
        var run = NewRun(maxRunning: 1);
        run.AdmitWait = TimeSpan.FromSeconds(60);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        run.WhileWaitingForLock = () => waiting.TrySetResult();
        run.BetweenCountAndWrite = async () =>
        {
            if (Interlocked.Increment(ref held) == 1)
            {
                // The first request has counted an empty ledger and not written yet, still holding the lock.
                reached.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            }
        };

        var first = run.RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);

            // Stays in the ledger until the second request has been answered, so the answer is the count and not the end of the run.
            await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return 1;
        }, Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var second = run.RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(2);
        }, Ct);

        var firstToFinish = await Task.WhenAny(waiting.Task, second);
        firstToFinish.Should().BeSameAs(waiting.Task, "the second request is held up by the lock the first one has not given up, and has not been answered");
        release.SetResult();
        var answer = await second;
        secondDone.SetResult();
        var firstResult = await first;

        firstResult.Admission.Should().Be(ScratchAdmission.Admitted);
        answer.Admission.Should().Be(ScratchAdmission.DeploymentBusy, "it counted the first request's row once the lock was free, long before the 60 second wait ran out");
        answer.Value.Should().Be(0, "the delegate of the refused request did not run");
    }

    /// <summary>A ledger row of a run whose clean up has failed <paramref name="failedPasses"/> janitor passes, with a lease still to run.</summary>
    private async Task<ScratchRun> StuckRowAsync(string realTenant, int failedPasses)
    {
        var row = await ScratchSeed.LedgerAsync(
            Store, ScratchTenants.NewSlug(), realTenant, DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Cleaning, Ct, failedPasses);
        _slugs.Add(row.Slug);
        return row;
    }

    [Fact]
    public async Task A_row_that_has_failed_the_bound_of_passes_no_longer_holds_its_tenant_s_place()
    {
        var real = RealHandle();
        var stuck = await StuckRowAsync(real, failedPasses: 5);
        var ran = false;

        var result = await NewRun(maxRunning: 4).RunAsync(real, null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Admitted, "the stuck row holds no live work, and the new run has a slug of its own");
        ran.Should().BeTrue();
        (await ScratchSeed.LedgerRowsAsync(Store, stuck.Slug, Ct)).Should().ContainSingle("the janitor still has the row to try");
    }

    [Fact]
    public async Task A_row_that_has_failed_the_bound_of_passes_no_longer_holds_a_place_in_the_cap()
    {
        await StuckRowAsync(RealHandle(), failedPasses: 5);
        var ran = false;

        var result = await NewRun(maxRunning: 1).RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Admitted);
        ran.Should().BeTrue();
    }

    [Fact]
    public async Task A_run_is_refused_when_the_ledger_holds_a_batch_of_rows_even_if_every_one_is_stuck()
    {
        // The batch of NewRun is 5: the most rows the ledger may hold, so one janitor pass reaches every one.
        for (var i = 0; i < 4; i++)
        {
            await StuckRowAsync(RealHandle(), failedPasses: 9);
        }

        var below = await NewRun(maxRunning: 4).RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(1);
        }, Ct);
        await StuckRowAsync(RealHandle(), failedPasses: 9);
        var ran = false;
        var atCeiling = await NewRun(maxRunning: 4).RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        below.Admission.Should().Be(ScratchAdmission.Admitted, "four stuck rows are one short of the ceiling");
        atCeiling.Admission.Should().Be(ScratchAdmission.DeploymentBusy, "no stuck row counts toward the places, but the ledger is full");
        ran.Should().BeFalse();
    }

    [Fact]
    public async Task A_row_one_pass_short_of_the_bound_still_holds_its_tenant_s_place_and_a_place_in_the_cap()
    {
        var real = RealHandle();
        await StuckRowAsync(real, failedPasses: 4);

        var sameTenant = await NewRun(maxRunning: 4).RunAsync(real, null, (_, _) => Task.FromResult(1), Ct);
        var otherTenant = await NewRun(maxRunning: 1).RunAsync(RealHandle(), null, (_, _) => Task.FromResult(1), Ct);

        sameTenant.Admission.Should().Be(ScratchAdmission.TenantBusy);
        otherTenant.Admission.Should().Be(ScratchAdmission.DeploymentBusy);
    }

    [Fact]
    public async Task A_refused_run_writes_nothing_and_leaves_no_ledger_row()
    {
        var run = NewRun(maxRunning: 1);
        var holder = await ScratchSeed.LedgerAsync(Store, ScratchTenants.NewSlug(), RealHandle(), DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Running, Ct);
        _slugs.Add(holder.Slug);
        var ran = false;

        var result = await run.RunAsync(RealHandle(), null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.DeploymentBusy);
        ran.Should().BeFalse();
        await using var query = Store.QuerySession();
        (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(1, "only the row that was there");
    }

    [Fact]
    public async Task A_clean_up_that_ends_with_rows_left_is_incomplete_and_the_ledger_row_stays_marked_for_the_janitor()
    {
        var cleaner = LateCleaner();
        string? slug = null;

        var result = await NewRun(cleaner).RunAsync(RealHandle(), null, async (scope, _) =>
        {
            slug = await WriteAsync(scope, 2);
            LateRowCleanup.Adds[slug] = 1;
            return 1;
        }, Ct);

        result.Cleaned.Should().BeFalse();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug!, Ct)).Should().BeGreaterThan(0, "the row put back is still there");
        var row = (await ScratchSeed.LedgerRowsAsync(Store, slug!, Ct)).Should().ContainSingle("a clean up that is not complete keeps its ledger row").Which;
        row.State.Should().Be(ScratchRunState.Cleaning);
    }

    [Fact]
    public async Task The_cleaner_answers_incomplete_and_names_what_is_left_when_a_row_is_put_back()
    {
        var cleaner = LateCleaner();
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.WriteAsync(Store, slug, 2, Ct);
        await ScratchSeed.LedgerAsync(Store, slug, RealHandle(), DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Running, Ct);
        LateRowCleanup.Adds[slug] = 1;

        var result = await cleaner.CleanAsync(slug, Ct);

        result.Kind.Should().Be(ScratchCleanKind.Incomplete);
        result.Remaining.Should().Contain(typeof(Content).FullName!);
    }

    private TenantDocumentWalker WalkerWithSkippedLibrary() => new(
        Store, _fixture.Services.GetRequiredService<TenantDocumentCatalog>(),
        _fixture.Services.GetRequiredService<barakoCMS.Modules.ModuleCatalogue>(), new SkippedModuleLibraries(["probe-library"]));

    [Fact]
    public async Task A_host_with_a_place_the_inventory_cannot_see_admits_no_run_and_writes_nothing()
    {
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services, WalkerWithSkippedLibrary());
        var ran = false;

        var result = await NewRun(cleaner).RunAsync(RealHandle(), null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Unsupported);
        result.Reason.Should().Contain("skipped library probe-library");
        ran.Should().BeFalse();
        await using var query = Store.QuerySession();
        (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(0, "no ledger row is written for a run that is refused");
    }

    [Fact]
    public async Task The_cleaner_of_such_a_host_never_calls_a_clean_up_complete_so_the_ledger_row_stays()
    {
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(_fixture.Services, WalkerWithSkippedLibrary());
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.LedgerAsync(Store, slug, RealHandle(), DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Running, Ct);

        var result = await cleaner.CleanAsync(slug, Ct);

        result.Kind.Should().Be(ScratchCleanKind.Incomplete, "a recount of zero cannot be believed when a table is unknown");
        result.Remaining.Should().Contain("skipped library probe-library");
    }

    [Fact]
    public async Task A_run_for_a_real_tenant_never_touches_that_tenants_rows_even_when_its_handle_holds_the_prefix_text()
    {
        var real = "acme-cfgtest-club";
        TenantHandles.IsValidHandle(real).Should().BeTrue();
        _slugs.Add(real);
        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = real, Name = real, Status = TenantStatus.Active });
            await shared.SaveChangesAsync(Ct);
        }

        await ScratchSeed.WriteAsync(Store, real, 3, Ct);
        var before = await ScratchSeed.CountsAsync(_fixture.Services, real, Ct);
        var floorsBefore = await ScratchSeed.FloorsAsync(Store, real, Ct);

        var result = await NewRun().RunAsync(real, null, async (scope, _) =>
        {
            await WriteAsync(scope, 2);
            return scope.Slug;
        }, Ct);

        result.Cleaned.Should().BeTrue();
        (await ScratchSeed.CountsAsync(_fixture.Services, real, Ct)).Should().BeEquivalentTo(before, "the run's real tenant is untouched");
        (await ScratchSeed.FloorsAsync(Store, real, Ct)).Should().Be(floorsBefore);
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, result.Value!, Ct)).Should().Be(0);
    }

    [Theory]
    [InlineData("cfgtest_0123456789abcdef0123")]
    [InlineData("Not A Handle")]
    [InlineData("")]
    public async Task A_run_cannot_be_started_for_a_slug_that_is_not_a_real_tenants(string real)
    {
        var act = async () => await NewRun().RunAsync(real, null, (_, _) => Task.FromResult(1), Ct);

        await act.Should().ThrowAsync<ArgumentException>();
        await using var query = Store.QuerySession();
        (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task The_cleaner_refuses_a_slug_that_is_not_scratch_a_slug_with_no_ledger_row_and_a_registered_tenant()
    {
        var real = RealHandle();
        var lookalike = $"cfgtest-{Guid.NewGuid():N}"[..28];
        var unledgered = ScratchTenants.NewSlug();
        var registered = ScratchTenants.NewSlug();
        _slugs.AddRange([real, lookalike, unledgered, registered]);
        foreach (var slug in new[] { real, lookalike, unledgered, registered })
        {
            await ScratchSeed.WriteAsync(Store, slug, 2, Ct);
        }

        await using (var shared = Store.LightweightSession())
        {
            shared.Store(new Tenant { Id = Guid.NewGuid(), Slug = registered, Name = registered, Status = TenantStatus.Active });
            await shared.SaveChangesAsync(Ct);
        }

        var future = DateTimeOffset.UtcNow.AddHours(1);
        await ScratchSeed.LedgerAsync(Store, real, real, future, ScratchRunState.Cleaning, Ct);
        await ScratchSeed.LedgerAsync(Store, lookalike, real, future, ScratchRunState.Cleaning, Ct);
        await ScratchSeed.LedgerAsync(Store, registered, real, future, ScratchRunState.Cleaning, Ct);
        var before = new Dictionary<string, long>();
        foreach (var slug in new[] { real, lookalike, unledgered, registered })
        {
            before[slug] = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);
            before[slug].Should().BeGreaterThan(0);
        }

        var cleaner = NewCleaner();

        (await cleaner.CleanAsync(real, Ct)).Kind.Should().Be(ScratchCleanKind.NotScratch, "a ledger row does not make a real tenant's slug cleanable");
        (await cleaner.CleanAsync(lookalike, Ct)).Kind.Should().Be(ScratchCleanKind.NotScratch, "the same text with a hyphen is a handle, not a scratch slug");
        (await cleaner.CleanAsync(unledgered, Ct)).Kind.Should().Be(ScratchCleanKind.NoLedgerRow, "no run made it");
        (await cleaner.CleanAsync(registered, Ct)).Kind.Should().Be(ScratchCleanKind.RealTenant, "a registered tenant is never cleaned");

        foreach (var slug in before.Keys)
        {
            (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(before[slug], $"{slug} was refused");
        }
    }

    [Fact]
    public async Task A_runs_files_are_erased_through_the_file_store_of_its_scope_until_none_is_left()
    {
        var calls = 0;
        var spy = new SpyFiles(true, _ => new FileEraseResult(Interlocked.Increment(ref calls) == 1 ? 2 : 0, []));

        var result = await NewRun(FilesCleaner()).RunAsync(RealHandle(), null, async (scope, _) =>
        {
            Spies[scope.Slug] = spy;
            return await WriteAsync(scope, 1);
        }, Ct);

        result.Cleaned.Should().BeTrue();
        spy.Calls.Should().HaveCount(2, "the file store is asked again until it answers that no file is left");
        spy.Calls[0].Should().BeEmpty("nothing is skipped at first");
        (await ScratchSeed.LedgerRowsAsync(Store, result.Value!, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_file_whose_bytes_could_not_be_removed_keeps_the_ledger_row_marked_for_the_janitor()
    {
        var stuck = Guid.NewGuid();
        var spy = new SpyFiles(true, skip => skip.Contains(stuck) ? new FileEraseResult(0, []) : new FileEraseResult(0, [stuck]));

        var result = await NewRun(FilesCleaner()).RunAsync(RealHandle(), null, async (scope, _) =>
        {
            Spies[scope.Slug] = spy;
            return await WriteAsync(scope, 1);
        }, Ct);

        result.Cleaned.Should().BeFalse("a file's bytes may still be there");
        spy.Calls.Should().HaveCount(2);
        spy.Calls[1].Should().Equal([stuck], "the failed id is passed back so the call goes on past it");
        (await ScratchSeed.LedgerRowsAsync(Store, result.Value!, Ct)).Should().ContainSingle("the clean up is not complete")
            .Which.State.Should().Be(ScratchRunState.Cleaning);
    }

    [Fact]
    public async Task A_host_whose_file_store_cannot_erase_a_tenants_files_admits_no_run_and_writes_nothing()
    {
        var real = RealHandle();
        Spies[real] = new SpyFiles(false, _ => new FileEraseResult(0, []));
        var ran = false;

        var result = await NewRun(FilesCleaner()).RunAsync(real, null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Unsupported);
        result.Reason.Should().Contain("does not implement EraseAllAsync");
        ran.Should().BeFalse();
        await using var query = Store.QuerySession();
        (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(0, "no ledger row is written for a run that is refused");
    }

    [Fact]
    public async Task The_cleaner_removes_nothing_and_never_calls_a_clean_up_complete_while_the_file_store_cannot_erase()
    {
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.WriteAsync(Store, slug, 1, Ct);
        await ScratchSeed.LedgerAsync(Store, slug, RealHandle(), DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Running, Ct);
        var spy = Spies[slug] = new SpyFiles(false, _ => new FileEraseResult(0, []));
        var cleaner = FilesCleaner();
        var before = await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct);

        var result = await cleaner.CleanAsync(slug, Ct);

        result.Kind.Should().Be(ScratchCleanKind.Incomplete);
        result.Remaining.Should().Contain(r => r.Contains("does not implement EraseAllAsync"));
        spy.Calls.Should().BeEmpty();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(before,
            "a file record is the only way to find its bytes, so nothing goes while they cannot");
    }

    [Fact]
    public async Task Under_erasure_mode_none_no_run_is_admitted_and_nothing_is_written()
    {
        var ran = false;

        var result = await NewRun(erasure: new ErasureOptions { Mode = ErasureMode.None, AcknowledgeNoErasure = true })
            .RunAsync(RealHandle(), null, (_, _) =>
            {
                ran = true;
                return Task.FromResult(1);
            }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Unsupported);
        result.Reason.Should().Contain("Erasure:Mode=None");
        ran.Should().BeFalse();
        await using var query = Store.QuerySession();
        (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(0);
    }

    [Fact]
    public async Task With_the_flag_on_a_suspected_pooler_admits_no_run_and_leaves_the_admission_lock_free()
    {
        var ran = false;
        ScratchRunResult<int> result;
        AdvisoryLease.ForcePoolerSuspected = true;
        try
        {
            result = await NewRun(configuration: RefuseBehindPooler()).RunAsync(RealHandle(), null, (_, _) =>
            {
                ran = true;
                return Task.FromResult(1);
            }, Ct);
        }
        finally
        {
            AdvisoryLease.ForcePoolerSuspected = null;
        }

        result.Admission.Should().Be(ScratchAdmission.Unsupported);
        result.Reason.Should().Contain(AdvisoryLease.RefuseBehindPoolerKey);
        ran.Should().BeFalse();
        await using (var query = Store.QuerySession())
        {
            (await query.Query<ScratchRun>().CountAsync(Ct)).Should().Be(0);
        }

        await using var admit = await AdvisoryLease.AcquireAsync(Store, ScratchLocks.Admit, Ct);
        admit.Should().NotBeNull("the refused request released the admission lock");
    }

    [Fact]
    public async Task With_the_flag_off_a_suspected_pooler_does_not_refuse_admission()
    {
        ScratchRunResult<string> result;
        AdvisoryLease.ForcePoolerSuspected = true;
        try
        {
            var flagOff = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [AdvisoryLease.RefuseBehindPoolerKey] = "false" })
                .Build();
            result = await NewRun(configuration: flagOff).RunAsync(RealHandle(), null, async (scope, _) => await WriteAsync(scope, 1), Ct);
        }
        finally
        {
            AdvisoryLease.ForcePoolerSuspected = null;
        }

        result.Admission.Should().Be(ScratchAdmission.Admitted, "the flag is what refuses, and a pooler is only suspected");
        result.Cleaned.Should().BeTrue();
    }

    [Fact]
    public async Task With_the_flag_on_a_host_with_no_pooler_is_admitted_and_cleaned()
    {
        ScratchRunResult<string> result;
        AdvisoryLease.ForcePoolerSuspected = false;
        try
        {
            result = await NewRun(configuration: RefuseBehindPooler()).RunAsync(RealHandle(), null, async (scope, _) => await WriteAsync(scope, 1), Ct);
        }
        finally
        {
            AdvisoryLease.ForcePoolerSuspected = null;
        }

        result.Admission.Should().Be(ScratchAdmission.Admitted);
        result.Cleaned.Should().BeTrue();
        (await ScratchSeed.TotalAsync(_fixture.Services, Store, result.Value!, Ct)).Should().Be(0);
    }
}
