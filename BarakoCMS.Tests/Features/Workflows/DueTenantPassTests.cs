using barakoCMS.Features.Workflows;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Features.Workflows.Outbox;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// With database enforcement off, a pass asks once which tenants have work due and visits only those
/// it would have listed.
/// </summary>
[Collection("Integration1")]
public class DueTenantPassTests
{
    private readonly IntegrationTestFixture _fixture;

    public DueTenantPassTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebApplication? _host;

    private static DateTimeOffset Past => DateTimeOffset.UtcNow.AddMinutes(-1);

    private static DateTimeOffset Future => DateTimeOffset.UtcNow.AddHours(1);

    [Fact]
    public async Task Each_job_does_the_due_work_of_one_tenant_among_many()
    {
        var jobs = await JobsAsync();
        for (var i = 0; i < 6; i++)
        {
            await jobs.IdleTenantAsync($"idle-{i}");
        }

        var busy = await jobs.TenantAsync("busy");
        var run = TenantJobs.Run();
        await jobs.StoreAsync(busy, run);
        await jobs.StoreAsync(busy, TenantJobs.Message(busy, Past));
        await jobs.StoreAsync(busy, TenantJobs.Build(busy, Past));

        var runner = jobs.Runner();
        await runner.RunOnceAsync(Ct);
        await runner.MeasureBacklogAsync(Ct);
        runner.Metrics.DueRuns.Value.Should().Be(0, "the one due run has run");

        (await AttemptsAsync(jobs, busy, run.Id)).Should().Be(1);
        var sent = await DatabaseCommandCounter.RecordAsync(async () =>
        {
            (await jobs.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct)).Should().Be(1);
            (await jobs.BuildHooks().SweepAllTenantsAsync(Ct)).Should().Be(1);
        });
        foreach (var table in new[] { "mt_doc_outbox_messages", "mt_doc_pending_builds" })
        {
            sent.Where(sql => sql.StartsWith("select", StringComparison.OrdinalIgnoreCase) && sql.Contains(table))
                .Should().HaveCount(2, $"{table} is asked for the due tenants, and then for the rows of the one that is due");
        }

        jobs.Sent.Should().HaveCount(2).And.OnlyContain(url => url.EndsWith("/busy"));
    }

    [Fact]
    public async Task The_backlog_count_adds_up_the_due_runs_of_every_tenant_that_has_one()
    {
        var jobs = await JobsAsync();
        await jobs.IdleTenantAsync("idle");
        var runner = jobs.Runner();
        await runner.RunOnceAsync(Ct);
        foreach (var tenant in new[] { "count-a", "count-b" })
        {
            await jobs.TenantAsync(tenant);
        }

        // The list the count walks is the one the last scan kept, so the tenants go in before a new one.
        var listing = jobs.Runner();
        await listing.RunOnceAsync(Ct);
        await jobs.StoreAsync("count-a", TenantJobs.Run(), TenantJobs.Run());
        await jobs.StoreAsync("count-b", TenantJobs.Run());

        (await listing.MeasureBacklogAsync(Ct)).Should().BeTrue();

        listing.Metrics.DueRuns.Value.Should().Be(3);
    }

    [Fact]
    public async Task The_due_run_query_names_every_shape_of_due_run_and_no_other()
    {
        var jobs = await JobsAsync();
        var shapes = new Dictionary<string, WorkflowRun>
        {
            ["due-pending"] = Shaped(RunStatus.Pending, Past),
            ["due-unstamped"] = Shaped(RunStatus.Pending, null),
            ["due-lapsed"] = Shaped(RunStatus.Running, Past),
            ["due-parked"] = Shaped(RunStatus.Parked, Past),
            ["not-retry"] = Shaped(RunStatus.Pending, Future),
            ["not-leased"] = Shaped(RunStatus.Running, Future),
            ["not-parked"] = Shaped(RunStatus.Parked, Future),
            ["not-parked-unstamped"] = Shaped(RunStatus.Parked, null),
            ["not-finished"] = Shaped(RunStatus.Succeeded, Past),
        };
        foreach (var (tenant, run) in shapes)
        {
            await jobs.TenantAsync(tenant);
            await jobs.StoreAsync(tenant, run);
        }

        // Held back by two waiting runs of the same status, so a look at only one of them misses it.
        await jobs.TenantAsync("due-among-waiting");
        await jobs.StoreAsync("due-among-waiting",
            Shaped(RunStatus.Pending, Future), Shaped(RunStatus.Pending, Past), Shaped(RunStatus.Pending, Future));

        var due = await NarrowAsync(jobs, [.. shapes.Keys, "due-among-waiting"], WorkflowRunner.PartitionsWithDueWorkSql);

        due.Should().Equal("due-pending", "due-unstamped", "due-lapsed", "due-parked", "due-among-waiting");
    }

    /// <summary>
    /// The table is stored in primary key order, where the planner finds that key cheap to walk, which
    /// would read finished runs to find the next tenant.
    /// </summary>
    [Fact]
    public async Task The_due_run_query_steps_through_the_status_and_tenant_index_only()
    {
        var jobs = await JobsAsync();
        await using var conn = jobs.Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);
        await using (var fill = conn.CreateCommand())
        {
            fill.CommandText =
                """
                insert into public.mt_doc_workflow_runs (tenant_id, id, data)
                select 't' || lpad((i / 50)::text, 5, '0'), gen_random_uuid(), jsonb_build_object('Status', 2 + i % 4, 'Pad', repeat('x', 500))
                from generate_series(1, 20000) i order by 1, 2;
                analyze public.mt_doc_workflow_runs;
                """;
            await fill.ExecuteNonQueryAsync(Ct);
        }

        var plan = new List<string>();
        await using (var explain = conn.CreateCommand())
        {
            explain.CommandText = "explain " + WorkflowRunner.PartitionsWithDueWorkSql.Replace("@now", "now()");
            await using var reader = await explain.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                plan.Add(reader.GetString(0));
            }
        }

        var reads = plan.Where(line => line.Contains(" on mt_doc_workflow_runs")).ToList();
        reads.Should().HaveCount(3);
        reads.Should().OnlyContain(line => line.Contains("Index") && line.Contains("mt_doc_workflow_runs_idx_status_tenant"));
    }

    [Fact]
    public async Task In_Single_due_work_is_done_wherever_it_is_and_the_whole_table_is_not_listed()
    {
        await JobsAsync();
        var single = new TenantJobs(_host!, new ConfigurationBuilder().Build());
        await single.TenantAsync("erased", TenantStatus.Erased);
        foreach (var tenant in new[] { "erased", "nobody-registered", StorageConstants.DefaultTenantId })
        {
            await single.StoreAsync(tenant, TenantJobs.Message(tenant, Past));
            await single.StoreAsync(tenant, TenantJobs.Build(tenant, Past));
        }

        var sent = await DatabaseCommandCounter.RecordAsync(async () =>
        {
            (await single.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct)).Should().Be(2);
            (await single.BuildHooks().SweepAllTenantsAsync(Ct)).Should().Be(2);
        });

        single.Sent.Should().HaveCount(4).And.NotContain(url => url.EndsWith("/erased"));
        var listings = sent.Where(sql => sql.Contains("distinct tenant_id")).ToList();
        listings.Should().HaveCount(2).And.OnlyContain(sql => sql.Contains("@now") || sql.Contains("$1"));
    }

    [Fact]
    public async Task With_enforcement_on_an_erased_default_tenant_takes_the_default_partition_off_the_list()
    {
        var jobs = await JobsAsync();
        await jobs.TenantAsync("listed");
        var enforced = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DatabaseTenancy.EnabledKey] = "true" }).Build();

        (await TenantPartitions.ListAsync(jobs.Store, enforced, "", Ct))
            .Should().BeEquivalentTo(StorageConstants.DefaultTenantId, "listed");

        await jobs.TenantAsync(Tenant.DefaultSlug, TenantStatus.Erased);

        (await TenantPartitions.ListAsync(jobs.Store, enforced, "", Ct)).Should().Equal("listed");
    }

    [Fact]
    public async Task A_listing_reads_the_tenants_once_and_not_their_whole_documents()
    {
        var jobs = await JobsAsync();
        await jobs.TenantAsync("listed");

        IReadOnlyList<string> listed = [];
        var sent = await DatabaseCommandCounter.RecordAsync(
            async () => listed = await TenantPartitions.ListAsync(jobs.Store, jobs.Configuration, "", Ct));

        listed.Should().Equal("listed");
        sent.Should().ContainSingle().Which.Should().Contain("Slug").And.NotContain("d.data from");
    }

    [Fact]
    public async Task The_due_message_query_names_only_pending_messages_whose_time_has_come()
    {
        var jobs = await JobsAsync();
        var shapes = new Dictionary<string, OutboxMessage>
        {
            ["due"] = TenantJobs.Message("due", Past),
            ["not-yet"] = TenantJobs.Message("not-yet", Future),
            ["sent"] = TenantJobs.Message("sent", Past, OutboxStatus.Delivered),
            ["dead"] = TenantJobs.Message("dead", Past, OutboxStatus.DeadLettered),
        };
        foreach (var (tenant, message) in shapes)
        {
            await jobs.TenantAsync(tenant);
            await jobs.StoreAsync(tenant, message);
        }

        var due = await NarrowAsync(jobs, [.. shapes.Keys], OutboxSender.PartitionsWithDueMessagesSql);

        due.Should().Equal("due");
    }

    [Fact]
    public async Task The_due_build_query_names_only_builds_whose_quiet_period_has_ended()
    {
        var jobs = await JobsAsync();
        foreach (var (tenant, fireAt) in new[] { ("due", Past), ("not-yet", Future) })
        {
            await jobs.TenantAsync(tenant);
            await jobs.StoreAsync(tenant, TenantJobs.Build(tenant, fireAt));
        }

        var due = await NarrowAsync(jobs, ["due", "not-yet"], BuildHookSweepService.PartitionsWithDueBuildsSql);

        due.Should().Equal("due");
    }

    [Fact]
    public async Task A_narrowing_that_fails_leaves_every_listed_tenant_to_be_visited()
    {
        var jobs = await JobsAsync();

        var due = await NarrowAsync(jobs, ["one", "two"], "select tenant_id from public.no_such_table where @now is null");

        due.Should().Equal("one", "two");
    }

    [Fact]
    public async Task Two_tenants_with_due_runs_are_served_in_turn_by_name()
    {
        var jobs = await JobsAsync();
        var runs = new List<(string Tenant, Guid Id)>();
        foreach (var tenant in new[] { "turn-b", "turn-a" })
        {
            await jobs.TenantAsync(tenant);
            for (var i = 0; i < 2; i++)
            {
                var run = TenantJobs.Run();
                await jobs.StoreAsync(tenant, run);
                runs.Add((tenant, run.Id));
            }
        }

        await jobs.IdleTenantAsync("turn-aa");
        var runner = jobs.Runner();
        var served = new List<string>();
        var done = new HashSet<Guid>();
        for (var pass = 0; pass < 4; pass++)
        {
            (await runner.RunOnceAsync(Ct)).Should().BeTrue();
            foreach (var (tenant, id) in runs)
            {
                if (!done.Contains(id) && await AttemptsAsync(jobs, tenant, id) == 1)
                {
                    done.Add(id);
                    served.Add(tenant);
                }
            }
        }

        served.Should().Equal("turn-a", "turn-b", "turn-a", "turn-b");
    }

    [Fact]
    public async Task A_tenant_that_becomes_due_after_the_list_was_read_is_served_on_the_next_pass()
    {
        var jobs = await JobsAsync();
        await jobs.TenantAsync("kept-a");
        await jobs.TenantAsync("kept-b");
        await jobs.StoreAsync("kept-a", TenantJobs.Run(), TenantJobs.Run());
        var runner = jobs.Runner();
        await runner.RunOnceAsync(Ct);

        var late = TenantJobs.Run();
        await jobs.StoreAsync("kept-b", late);
        await runner.RunOnceAsync(Ct);

        runner.PartitionScans.Should().Be(1, "the second pass has to run on the kept list to prove anything");
        (await AttemptsAsync(jobs, "kept-b", late.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Messages_and_builds_of_two_tenants_go_in_the_order_the_tenants_are_listed()
    {
        var jobs = await JobsAsync();
        foreach (var tenant in new[] { "order-b", "order-idle", "order-a" })
        {
            await jobs.TenantAsync(tenant);
        }

        foreach (var tenant in new[] { "order-a", "order-b" })
        {
            await jobs.StoreAsync(tenant, TenantJobs.Message(tenant, Past));
            await jobs.StoreAsync(tenant, TenantJobs.Build(tenant, Past));
        }

        var listed = (await TenantPartitions.ListAsync(jobs.Store, jobs.Configuration, "", Ct))
            .Where(t => t != "order-idle").ToList();
        listed.Should().HaveCount(2);

        await jobs.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct);
        jobs.Sent.Select(url => url.Split('/')[^1]).Should().Equal(listed);

        jobs.Sent.Clear();
        await jobs.BuildHooks().SweepAllTenantsAsync(Ct);
        jobs.Sent.Select(url => url.Split('/')[^1]).Should().Equal(listed);
    }

    /// <summary>
    /// A suspended tenant is not one of the skipped kinds: work queued before it was switched off still runs.
    /// </summary>
    [Fact]
    public async Task Due_work_of_a_tenant_the_list_leaves_out_stays_where_it_is()
    {
        var jobs = await JobsAsync();
        await jobs.TenantAsync("kept");
        await jobs.TenantAsync("suspended", TenantStatus.Suspended);
        await jobs.TenantAsync("erased", TenantStatus.Erased);
        var scratch = await jobs.TenantAsync(ScratchTenants.NewSlug());
        string[] skipped = ["erased", scratch, "unregistered", StorageConstants.DefaultTenantId];
        var runs = new Dictionary<string, Guid>();
        foreach (var tenant in skipped.Append("kept").Append("suspended"))
        {
            var run = TenantJobs.Run();
            await jobs.StoreAsync(tenant, run);
            await jobs.StoreAsync(tenant, TenantJobs.Message(tenant, Past));
            await jobs.StoreAsync(tenant, TenantJobs.Build(tenant, Past));
            runs[tenant] = run.Id;
        }

        var runner = jobs.Runner();
        await runner.RunOnceAsync(Ct);
        await runner.MeasureBacklogAsync(Ct);
        runner.Metrics.DueRuns.Value.Should().Be(1, "one of the two listed runs has run and no skipped one is counted");
        await runner.RunOnceAsync(Ct);
        (await runner.RunOnceAsync(Ct)).Should().BeFalse();
        (await jobs.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct)).Should().Be(2);
        (await jobs.BuildHooks().SweepAllTenantsAsync(Ct)).Should().Be(2);

        jobs.Sent.Should().HaveCount(4).And.OnlyContain(url => url.EndsWith("/kept") || url.EndsWith("/suspended"));
        foreach (var tenant in skipped)
        {
            (await AttemptsAsync(jobs, tenant, runs[tenant])).Should().Be(0, $"{tenant} is skipped");
        }
    }

    /// <summary>
    /// Under enforcement the due queries are not sent, and each job goes on visiting every tenant.
    /// </summary>
    [Fact]
    public async Task With_enforcement_on_each_job_visits_every_tenant()
    {
        var jobs = new TenantJobs(await EnforcedDatabaseHost.BuildAsync(
            _fixture.ConnectionString, Ct, modules => modules.Discover = false,
            settings: new Dictionary<string, string?> { [TenancyOptions.ModeKey] = "Multi" }));

        for (var i = 0; i < 2; i++)
        {
            await jobs.IdleTenantAsync($"rls-{i}");
        }

        var few = await IdlePassesAsync(jobs);
        for (var i = 2; i < 8; i++)
        {
            await jobs.IdleTenantAsync($"rls-{i}");
        }

        var many = await IdlePassesAsync(jobs);

        few.Should().HaveCount(4);
        for (var job = 0; job < 4; job++)
        {
            many[job].Count.Should().BeGreaterThanOrEqualTo(few[job].Count + 6, $"job {job} asks each of the six new tenants");
            many[job].Should().NotContain(sql => sql.Contains("distinct "));
        }
    }

    private static async Task<List<IReadOnlyList<string>>> IdlePassesAsync(TenantJobs jobs)
    {
        var runner = jobs.Runner();
        return
        [
            await DatabaseCommandCounter.RecordAsync(() => runner.RunOnceAsync(Ct)),
            await DatabaseCommandCounter.RecordAsync(() => runner.MeasureBacklogAsync(Ct)),
            await DatabaseCommandCounter.RecordAsync(() => jobs.Outbox().SweepAllTenantsAsync(DateTimeOffset.UtcNow, Ct)),
            await DatabaseCommandCounter.RecordAsync(() => jobs.BuildHooks().SweepAllTenantsAsync(Ct)),
        ];
    }

    private async Task<TenantJobs> JobsAsync()
    {
        var jobs = new TenantJobs(_host ??= await OwnDatabaseHost.BuildAsync(_fixture.ConnectionString, Ct));
        await jobs.ResetAsync();
        return jobs;
    }

    private static Task<IReadOnlyList<string>> NarrowAsync(TenantJobs jobs, string[] listed, string sql) =>
        TenantPartitions.NarrowToDueAsync(
            jobs.Store, jobs.Configuration, listed, sql, DateTimeOffset.UtcNow, NullLogger.Instance, Ct);

    private static WorkflowRun Shaped(RunStatus status, DateTimeOffset? nextDueAt)
    {
        var run = TenantJobs.Run();
        run.Status = status;
        run.NextDueAt = nextDueAt;
        return run;
    }

    private static async Task<int> AttemptsAsync(TenantJobs jobs, string tenant, Guid runId)
    {
        await using var session = jobs.Store.QuerySession(tenant);
        var run = await session.LoadAsync<WorkflowRun>(runId, Ct);
        run.Should().NotBeNull();
        return run!.Actions[0].Attempts;
    }
}
