using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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

    public async ValueTask DisposeAsync()
    {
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

    private ScratchTenantRun NewRun(ScratchCleaner? cleaner = null, int maxRunning = 4, int runSeconds = 60) =>
        new(Store, _fixture.Services, cleaner ?? NewCleaner(),
            new ScratchOptions(maxRunning, TimeSpan.FromSeconds(runSeconds), TimeSpan.FromHours(1), 5),
            TimeProvider.System, NullLogger<ScratchTenantRun>.Instance);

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
        var secondDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        run.BetweenCountAndWrite = async () =>
        {
            if (Interlocked.Increment(ref held) == 1)
            {
                // The first request has counted an empty ledger and not written yet: the second one comes in now.
                await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
            }
        };

        var first = run.RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(1);
        }, Ct);
        await Task.Delay(500, Ct);
        var second = await run.RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(2);
        }, Ct);
        secondDone.SetResult();
        var firstResult = await first;

        firstResult.Admission.Should().Be(ScratchAdmission.Admitted);
        second.Admission.Should().Be(ScratchAdmission.DeploymentBusy, "the count and the write happen under one lock");
        second.Value.Should().Be(0, "the delegate of the refused request did not run");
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
    public async Task A_run_for_a_real_tenant_never_touches_that_tenants_rows_even_when_its_handle_holds_the_prefix_text()
    {
        var real = $"acme-{ScratchTenants.Prefix}club";
        TenantHandles.IsValidHandle(real).Should().BeTrue("the prefix is reserved at the start only");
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
    [InlineData("cfgtest-abc")]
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
        var lookalike = $"x{ScratchTenants.Prefix}{Guid.NewGuid():N}"[..30];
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
        (await cleaner.CleanAsync(lookalike, Ct)).Kind.Should().Be(ScratchCleanKind.NotScratch, "the prefix has to be at the start");
        (await cleaner.CleanAsync(unledgered, Ct)).Kind.Should().Be(ScratchCleanKind.NoLedgerRow, "no run made it");
        (await cleaner.CleanAsync(registered, Ct)).Kind.Should().Be(ScratchCleanKind.RealTenant, "a registered tenant is never cleaned");

        foreach (var slug in before.Keys)
        {
            (await ScratchSeed.TotalAsync(_fixture.Services, Store, slug, Ct)).Should().Be(before[slug], $"{slug} was refused");
        }
    }
}
