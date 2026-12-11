using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Rollups;
using barakoCMS.Models;
using FastEndpoints;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine;
using Xunit;

namespace BarakoCMS.Tests.Jobs;

/// <summary>
/// The background job worker never claims, counts or purges the jobs of a scratch tenant, the message dispatcher
/// runs none of its messages, and a rollup over its writes queues no drain. Each is shown beside a real tenant in the
/// same place, which is served.
/// </summary>
/// <remarks>
/// The queries under test are the ones read when Postgres does not enforce the tenant filter: every tenant's jobs
/// in one query. With it on, the registry is read instead and a scratch slug is already out of it.
/// Every job here is on a queue of the test's own, which no worker serves.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchJobExclusionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private readonly List<string> _tenants = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var tenant in _tenants)
        {
            await using var session = Store.LightweightSession(tenant);
            session.DeleteWhere<JobRecord>(_ => true);
            session.DeleteWhere<RollupMark>(_ => true);
            await session.SaveChangesAsync();
        }
    }

    private string Scratch() => Track(ScratchTenants.NewSlug());

    private string Real() => Track($"jobs-{Guid.NewGuid():N}"[..20]);

    private string Track(string tenant)
    {
        _tenants.Add(tenant);
        return tenant;
    }

    private static string NewQueue() => $"scratch-jobs-{Guid.NewGuid():N}";

    private MartenJobStorageProvider Provider(JobMetrics metrics)
    {
        var gate = new JobStorageGate();
        gate.Open();

        return new MartenJobStorageProvider(
            Store,
            new HttpContextAccessor(),
            new JobOptions(),
            NullLogger<MartenJobStorageProvider>.Instance,
            gate,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [DatabaseTenancy.EnabledKey] = "false" })
                .Build(),
            metrics);
    }

    private static JobMetrics OwnMetrics() => new(Prometheus.Metrics.NewCustomRegistry());

    private async Task<JobRecord> StoreAsync(string tenant, string queue, Action<JobRecord>? shape = null)
    {
        var now = DateTime.UtcNow;
        var record = new JobRecord
        {
            TrackingID = Guid.NewGuid(),
            QueueID = queue,
            CommandType = queue,
            CommandJson = "{}",
            CreatedAt = now,
            ExecuteAfter = now.AddMinutes(-1),
            DequeueAfter = now.AddMinutes(-1),
            ExpireOn = now.AddHours(4),
            MaxAttempts = 2,
            State = JobState.Pending,
        };
        shape?.Invoke(record);

        await using var session = Store.LightweightSession(tenant);
        session.Store(record);
        await session.SaveChangesAsync(Ct);

        return record;
    }

    private async Task<JobRecord?> LoadAsync(string tenant, Guid id)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.LoadAsync<JobRecord>(id, Ct);
    }

    private static T SearchParams<T>(params (string Name, object Value)[] values) where T : struct
    {
        object boxed = default(T);
        foreach (var (name, value) in values)
        {
            typeof(T).GetProperty(name)!.GetSetMethod(nonPublic: true)!.Invoke(boxed, [value]);
        }

        return (T)boxed;
    }

    [Fact]
    public async Task A_scratch_tenants_job_is_not_claimed_and_a_real_tenants_in_the_same_queue_is()
    {
        var queue = NewQueue();
        var scratch = Scratch();
        var real = Real();
        var scratchJob = await StoreAsync(scratch, queue);
        var realJob = await StoreAsync(real, queue);

        var claimed = await Provider(OwnMetrics()).GetNextBatchAsync(SearchParams<PendingJobSearchParams<JobRecord>>(
            ("QueueID", queue),
            ("Match", (System.Linq.Expressions.Expression<Func<JobRecord, bool>>)(r => r.QueueID == queue)),
            ("Limit", 10),
            ("ExecutionTimeLimit", TimeSpan.FromMinutes(1)),
            ("CancellationToken", Ct)));

        claimed.Should().ContainSingle("a worker serves every tenant but a scratch one").Which.TrackingID.Should().Be(realJob.TrackingID);
        (await LoadAsync(real, realJob.TrackingID))!.State.Should().Be(JobState.Running);
        (await LoadAsync(scratch, scratchJob.TrackingID))!.State.Should().Be(JobState.Pending, "nothing leased it");
    }

    [Fact]
    public async Task A_scratch_tenants_jobs_are_in_no_gauge_and_a_real_tenants_are()
    {
        var metrics = OwnMetrics();
        var provider = Provider(metrics);
        var scratch = Scratch();
        var real = Real();
        var queue = NewQueue();

        (await provider.MeasureAsync(Ct)).Should().BeTrue();
        var dueBefore = metrics.Due.Value;
        var deadBefore = metrics.DeadLetteredJobs.Value;

        for (var i = 0; i < 3; i++)
        {
            await StoreAsync(scratch, queue, r => r.ExecuteAfter = r.DequeueAfter = DateTime.UtcNow.AddDays(-30));
            await StoreAsync(scratch, queue, r => { r.State = JobState.DeadLettered; r.CompletedAt = DateTime.UtcNow; });
        }

        (await provider.MeasureAsync(Ct)).Should().BeTrue();

        metrics.Due.Value.Should().BeLessThanOrEqualTo(dueBefore, "three due jobs of a scratch tenant are not due work");
        metrics.OldestDueAge.Value.Should().BeLessThan(TimeSpan.FromDays(20).TotalSeconds, "the oldest job is a scratch tenant's, from 30 days ago");
        metrics.DeadLetteredJobs.Value.Should().BeLessThanOrEqualTo(deadBefore, "three dead letters of a scratch tenant are not counted");

        // Three days old, and the scratch jobs above are 30: the oldest age is the real job's only when the scratch ones are left out.
        await StoreAsync(real, queue, r => r.ExecuteAfter = r.DequeueAfter = DateTime.UtcNow.AddDays(-3));
        await StoreAsync(real, queue, r => { r.State = JobState.DeadLettered; r.CompletedAt = DateTime.UtcNow; });

        (await provider.MeasureAsync(Ct)).Should().BeTrue();

        metrics.Due.Value.Should().BeGreaterThanOrEqualTo(1, "a real tenant's due job is counted");
        metrics.OldestDueAge.Value.Should().BeInRange(TimeSpan.FromDays(2.9).TotalSeconds, TimeSpan.FromDays(10).TotalSeconds,
            "the oldest due job is the real tenant's, and not a scratch tenant's from 30 days ago");
        metrics.DeadLetteredJobs.Value.Should().BeGreaterThanOrEqualTo(deadBefore + 1);
    }

    [Fact]
    public async Task The_purge_leaves_a_scratch_tenants_job_and_removes_a_real_tenants()
    {
        var queue = NewQueue();
        var scratch = Scratch();
        var real = Real();
        var scratchJob = await StoreAsync(scratch, queue, r => r.IsComplete = true);
        var realJob = await StoreAsync(real, queue, r => r.IsComplete = true);

        await Provider(OwnMetrics()).PurgeStaleJobsAsync(SearchParams<StaleJobSearchParams<JobRecord>>(
            ("Match", (System.Linq.Expressions.Expression<Func<JobRecord, bool>>)(r => r.QueueID == queue)),
            ("CancellationToken", Ct)));

        (await LoadAsync(real, realJob.TrackingID)).Should().BeNull("a completed job is purged");
        (await LoadAsync(scratch, scratchJob.TrackingID)).Should().NotBeNull("the worker never purges a scratch tenant's jobs");
    }

    [Theory]
    [InlineData("cfgtest_0123456789abcdef0123", true)]
    [InlineData("cfgtest_0123456789abcdef012", false)]
    [InlineData("cfgtest_0123456789abcdef01234", false)]
    [InlineData("cfgtest_0123456789ABCDEF0123", false)]
    [InlineData("cfgtest_0123456789abcdef012g", false)]
    [InlineData("cfgtest-0123456789abcdef0123", false)]
    [InlineData("cfgtestx0123456789abcdef0123", false)]
    [InlineData("xcfgtest_0123456789abcdef0123", false)]
    [InlineData("acme", false)]
    public async Task The_condition_on_the_tenant_column_agrees_with_the_slug_rule(string slug, bool scratch)
    {
        ScratchTenants.IsScratch(slug).Should().Be(scratch);

        await using var query = Store.QuerySession();
        var matches = (await query.QueryAsync<bool>("select cast(? as text) ~ ?", Ct, slug, ScratchTenantSql.Pattern)).Single();

        matches.Should().Be(scratch, "the pattern the queues use is the rule, and not a like with an underscore that means any character");
    }

    [Fact]
    public async Task The_message_dispatcher_runs_nothing_for_a_scratch_tenant_and_looks_at_a_real_tenants_message()
    {
        var message = new DurableMessage("a-message", typeof(string).AssemblyQualifiedName!, "\"hello\"");
        var scopes = Substitute.For<IServiceScopeFactory>();
        var dispatcher = new DurableMessageDispatcher();

        var log = new ListLogger();
        var slug = ScratchTenants.NewSlug();

        await dispatcher.Handle(message, new Envelope { TenantId = slug }, scopes, log, Ct);

        scopes.DidNotReceive().CreateScope();
        var line = log.Lines.Should().ContainSingle().Which;
        line.Level.Should().Be(LogLevel.Debug);
        line.Text.Should().Contain(slug).And.Contain(typeof(string).AssemblyQualifiedName!).And.NotContain("hello", "never the body");

        var real = async () => await dispatcher.Handle(message, new Envelope { TenantId = "acme-real" }, scopes, new ListLogger(), Ct);

        await real.Should().ThrowAsync<InvalidOperationException>("a substitute scope has no tenant context, which is past the point this tests");
        scopes.Received(1).CreateScope();
    }

    [Fact]
    public async Task A_rollup_wake_in_a_scratch_tenant_queues_no_drain_and_one_in_a_real_tenant_does()
    {
        var scratch = Scratch();
        var real = Real();
        var drain = typeof(RollupDrainCommand).FullName!;

        foreach (var tenant in new[] { scratch, real })
        {
            await using var session = Store.LightweightSession(tenant);
            await RollupMarks.WakeAsync(session, Ct);
            await session.SaveChangesAsync(Ct);
        }

        await using var query = Store.QuerySession(real);
        (await query.Query<JobRecord>().Where(r => r.CommandType == drain).AnyAsync(Ct)).Should().BeTrue(
            "a real tenant's write queues the drain, so the check below is not an empty one");

        await using var scratchQuery = Store.QuerySession(scratch);
        (await scratchQuery.Query<JobRecord>().Where(r => r.CommandType == drain).AnyAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_drain_that_has_more_to_do_in_a_scratch_tenant_queues_no_second_one()
    {
        var scratch = Scratch();
        var real = Real();
        var drain = typeof(RollupDrainCommand).FullName!;

        await RollupDrain.QueueAsync(Store, scratch, TimeSpan.FromSeconds(1), Ct);
        await RollupDrain.QueueAsync(Store, real, TimeSpan.FromSeconds(1), Ct);

        await using var query = Store.QuerySession(real);
        (await query.Query<JobRecord>().Where(r => r.CommandType == drain).AnyAsync(Ct)).Should().BeTrue();

        await using var scratchQuery = Store.QuerySession(scratch);
        (await scratchQuery.Query<JobRecord>().Where(r => r.CommandType == drain).AnyAsync(Ct)).Should().BeFalse();
    }

    private sealed class ListLogger : ILogger<DurableMessageDispatcher>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(
            LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((level, formatter(state, exception)));
    }
}
