using System.Diagnostics;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Tests.Features.Workflows;

/// <summary>
/// What the runner claims and in what order: a due run is not hidden by runs that are not due, a
/// tenant with a backlog does not keep the next one waiting, a tenant that throws does not stop the
/// rest, and a drain does not list partitions once per action.
/// </summary>
/// <remarks>
/// Each test seeds a tenant of its own. The runner reads the twenty oldest candidates per tenant, so
/// in the default tenant the runs other classes left behind would decide what a test sees.
///
/// The fixture's hosted runner polls the same database and can claim anything seeded here. A test
/// that asserts on what happened to a run holds whichever runner did it. A test that counts passes,
/// claims or scans stops the hosted runner for its duration. The actions used need no handler on any
/// particular host: "NoSuchAction" fails for good on its first attempt everywhere, and
/// <see cref="CountingRunnerAction"/> is registered on the fixture.
/// </remarks>
[Collection("Integration2")]
public class WorkflowRunnerFairClaimTests
{
    private const string NoHandler = "NoSuchAction";

    private readonly IntegrationTestFixture _factory;

    public WorkflowRunnerFairClaimTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _factory.Services.GetRequiredService<IDocumentStore>();

    /// <summary>
    /// Exactly the candidate limit in backoff, all older than the one run that is due.
    /// </summary>
    /// <remarks>
    /// With fewer than twenty the due run is among the candidates either way and the test proves
    /// nothing. Filtering after the read, the twenty oldest are all skipped and the pass ends.
    /// </remarks>
    [Fact]
    public async Task A_due_run_behind_twenty_runs_in_backoff_is_executed()
    {
        var tenant = NewTenant();
        var old = DateTimeOffset.UtcNow.AddHours(-2);

        var waiting = new List<Guid>();
        for (var i = 0; i < WorkflowRunner.CandidatesPerPass; i++)
        {
            waiting.Add(await SeedAsync(tenant, NoHandler, old.AddSeconds(i), nextAttemptAt: ParkedUntil));
        }

        var due = await SeedAsync(tenant, NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null);

        await DrainAsync(NewRunner());

        var ran = await SettledAsync(tenant, due);
        ran.Actions[0].Status.Should().Be(AttemptStatus.Failed, "the due run was reached and its action ran");
        ran.Actions[0].Attempts.Should().Be(1);

        waiting.Should().HaveCount(20);
        foreach (var id in waiting)
        {
            var run = await LoadAsync(tenant, id);
            run.Actions[0].Attempts.Should().Be(0, "a run in backoff is left alone until its wait ends");
        }
    }

    /// <summary>
    /// Two runners draining the same due runs at once, with the hosted runner as a third.
    /// </summary>
    /// <remarks>
    /// Due-ness in the query means every node is offered the same runs at the same moment, so the
    /// optimistic claim is all that keeps an action from running twice. Counted in the action, since
    /// the run record reads one attempt either way.
    /// </remarks>
    [Fact]
    public async Task Two_runners_on_one_database_run_each_attempt_once()
    {
        var tenant = NewTenant();
        var contentId = Guid.NewGuid();

        await using (var session = Store.LightweightSession(tenant))
        {
            session.Store(new Content
            {
                Id = contentId,
                ContentType = "article",
                Status = ContentStatus.Published,
                Data = new Dictionary<string, object>(),
            });
            await session.SaveChangesAsync(Ct);
        }

        var runs = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            runs.Add(await SeedAsync(tenant, "CountingRunner", DateTimeOffset.UtcNow, nextAttemptAt: null, contentId));
        }

        await Task.WhenAll(
            Task.Run(() => DrainAsync(NewRunner()), Ct),
            Task.Run(() => DrainAsync(NewRunner()), Ct));

        runs.Should().HaveCount(12);
        foreach (var id in runs)
        {
            var run = await SettledAsync(tenant, id);
            run.Actions[0].Status.Should().Be(AttemptStatus.Succeeded);

            CountingRunnerAction.RunsByKey.GetValueOrDefault(run.Actions[0].IdempotencyKey)
                .Should().Be(1, "an attempt two nodes both ran is a message sent twice");
        }
    }

    /// <summary>
    /// A run stored before NextDueAt existed has no value, and is still claimed when it is due.
    /// </summary>
    [Fact]
    public async Task A_due_run_stored_without_a_next_due_value_is_still_executed()
    {
        var tenant = NewTenant();

        // Held back by a NextDueAt in the future while the field is removed, or a runner could
        // claim it first and the run under test would never have been without the field.
        var id = await SeedAsync(tenant, NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null, heldUntil: ParkedUntil);
        await RemoveNextDueAsync(id);

        await DrainAsync(NewRunner());

        var ran = await SettledAsync(tenant, id);
        ran.Actions[0].Status.Should().Be(AttemptStatus.Failed, "a missing value reads as due");
        ran.Actions[0].Attempts.Should().Be(1);
    }

    /// <summary>
    /// A run stored without the value that is not due gets the value written, so it stops taking one
    /// of the twenty candidate slots on every pass.
    /// </summary>
    [Fact]
    public async Task A_waiting_run_stored_without_a_next_due_value_has_it_written_on_first_look()
    {
        var tenant = NewTenant();
        var id = await SeedAsync(tenant, NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: ParkedUntil);
        await RemoveNextDueAsync(id);

        await DrainAsync(NewRunner());

        var run = await LoadAsync(tenant, id);
        run.Actions[0].Attempts.Should().Be(0, "it is not due");
        run.NextDueAt.Should().Be(run.Actions[0].NextAttemptAt);
    }

    /// <summary>
    /// Two tenants with four due runs each. After four of the eight have run, each tenant has had two.
    /// </summary>
    /// <remarks>
    /// Symmetric on purpose. Without the rotation every pass starts from the same tenant, whichever
    /// one the partition list happens to put first, and that tenant has enough work for the first
    /// four, so the split is four and none. Either order fails, which a busy tenant and a quiet one
    /// would not: listed quiet first, the quiet one is served on the first pass anyway.
    ///
    /// Counted in runs executed rather than passes made, so a retry some other class left behind
    /// coming due and taking a pass does not change the split.
    /// </remarks>
    [Fact]
    public async Task Two_tenants_with_due_work_are_served_in_turn()
    {
        await WithHostedRunnerPausedAsync(async () =>
        {
            await DrainAsync(NewRunner());

            var prefix = NewTenant();
            var tenants = new[] { prefix + "-a", prefix + "-b" };
            var seeded = new Dictionary<string, List<Guid>>();

            foreach (var tenant in tenants)
            {
                seeded[tenant] = [];
                for (var i = 0; i < 4; i++)
                {
                    seeded[tenant].Add(await SeedAsync(tenant, NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null));
                }
            }

            var runner = NewRunner();
            var executed = new Dictionary<string, int>();
            var passes = 0;

            do
            {
                (await runner.RunOnceAsync(Ct)).Should().BeTrue("eight runs are due");
                (++passes).Should().BeLessThan(50, "four of the eight should have run long before this");

                foreach (var (tenant, ids) in seeded)
                {
                    executed[tenant] = 0;
                    foreach (var id in ids)
                    {
                        if ((await LoadAsync(tenant, id)).Actions[0].Attempts == 1) executed[tenant]++;
                    }
                }
            }
            while (executed.Values.Sum() < 4);

            executed.Should().HaveCount(2);
            executed.Values.Should().OnlyContain(count => count == 2,
                "each pass starts after the tenant the last one served, so the two take turns");
        });
    }

    [Fact]
    public async Task An_idle_pass_lists_the_partitions_once()
    {
        await WithHostedRunnerPausedAsync(async () =>
        {
            var runner = NewRunner();

            int before;
            bool did;
            var passes = 0;

            do
            {
                before = runner.PartitionScans;
                did = await runner.RunOnceAsync(Ct);
                (++passes).Should().BeLessThan(200, "the runner should drain rather than find work forever");
            }
            while (did);

            (runner.PartitionScans - before).Should().Be(1);
        });
    }

    /// <summary>
    /// Draining a backlog used to list the partitions once per action claimed.
    /// </summary>
    [Fact]
    public async Task A_drain_does_not_list_the_partitions_once_per_action()
    {
        await WithHostedRunnerPausedAsync(async () =>
        {
            await DrainAsync(NewRunner());

            var tenant = NewTenant();
            for (var i = 0; i < 12; i++)
            {
                await SeedAsync(tenant, NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null);
            }

            var runner = NewRunner();
            var timer = Stopwatch.StartNew();
            var claims = 0;

            while (await runner.RunOnceAsync(Ct))
            {
                (++claims).Should().BeLessThan(200, "the runner should drain rather than find work forever");
            }

            timer.Stop();

            claims.Should().BeGreaterThanOrEqualTo(12, "no other runner is polling, so this one claimed all twelve");

            // One list to start, one before reporting idle, and one more for each idle interval the
            // drain lasted, which is how long a kept list is trusted. One more because the list covers
            // every tenant in the shared database, so work another test leaves can force one rescan.
            // A rescan only finds work the kept list missed, which is another test's tenant, so each
            // one beyond that is paid for by a claim past our twelve. Listing per action is thirteen
            // plus one for each of those claims.
            var allowed = 3 + (int)(timer.Elapsed / WorkflowRunner.Idle) + (claims - 12);
            runner.PartitionScans.Should().BeLessThanOrEqualTo(allowed);
        });
    }

    /// <summary>
    /// Three tenants, and the middle one holds a run that cannot be read. The other two are served.
    /// </summary>
    /// <remarks>
    /// The due query selects ids, so it offers the broken run, and loading it throws. Uncaught, that
    /// ends the pass at the middle tenant every time, and the tenant after it is never reached.
    /// </remarks>
    [Fact]
    public async Task A_tenant_whose_run_cannot_be_read_does_not_stop_the_others()
    {
        await WithHostedRunnerPausedAsync(async () =>
        {
            await DrainAsync(NewRunner());

            var prefix = NewTenant();
            var first = await SeedAsync(prefix + "-a", NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null);
            var broken = await SeedAsync(prefix + "-b", NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null);
            var last = await SeedAsync(prefix + "-c", NoHandler, DateTimeOffset.UtcNow, nextAttemptAt: null);

            await ExecuteSqlAsync(
                "update public.mt_doc_workflow_runs set data = jsonb_set(data, '{Actions}', '\"not a list\"'::jsonb) "
              + $"where id = '{broken}'");

            try
            {
                await DrainAsync(NewRunner());

                (await LoadAsync(prefix + "-a", first)).Actions[0].Attempts.Should().Be(1);
                (await LoadAsync(prefix + "-c", last)).Actions[0].Attempts.Should().Be(1,
                    "the tenant after the one that throws is still reached");
            }
            finally
            {
                // Left in place it would throw in every later drain, in this class and in others.
                await ExecuteSqlAsync($"delete from public.mt_doc_workflow_runs where id = '{broken}'");
            }
        });
    }

    /// <summary>
    /// The filter of the partition scan can be served by an index on Status.
    /// </summary>
    /// <remarks>
    /// The filter alone, without the distinct. With it the planner may walk the primary key, which
    /// leads with tenant_id, and apply the filter row by row, and that plan says nothing about the
    /// cast. Sequential scans are switched off so the size of the table does not decide.
    /// What is checked is that the cast is an index condition, not which index carries it: the table
    /// is shared, so its statistics come from whatever earlier tests left, and the planner can pick
    /// the status index or the content, status and tenant index (#1353) for the same filter. Either
    /// proves the cast matches the index expression. A filter whose cast did not match would show up
    /// as a Filter line on a scan of some other index, never as an Index Cond.
    /// </remarks>
    [Fact]
    public async Task The_partition_scan_filter_uses_the_status_index()
    {
        var plan = await PlanWithoutSeqScanAsync(WorkflowRunner.UnfinishedFilter);

        WorkflowRunner.PartitionsWithWorkSql.Should().EndWith(WorkflowRunner.UnfinishedFilter,
            "the plan above has to be for the filter the runner sends");
        plan.Should().NotBeEmpty();
        plan.Should().Contain(line => line.TrimStart().StartsWith("Index Cond:") && line.Contains("((data ->> 'Status'::text))::integer"),
            "the Status cast in the filter has to be served as an index condition");
    }

    /// <summary>
    /// The filter of the due query can be served by an index on Status, so finished runs need not be read.
    /// </summary>
    /// <remarks>
    /// The filter alone, for the reason <see cref="The_partition_scan_filter_uses_the_status_index"/> gives,
    /// and it says nothing about which plan a large table gets.
    /// </remarks>
    [Fact]
    public async Task The_due_run_filter_uses_the_status_index()
    {
        var plan = await PlanWithoutSeqScanAsync(WorkflowRunner.DueWorkFilter, DateTimeOffset.UtcNow);

        WorkflowRunner.PartitionsWithDueWorkSql.Should().EndWith(WorkflowRunner.DueWorkFilter,
            "the plan above has to be for the filter the runner sends");
        plan.Should().NotBeEmpty();
        plan.Should().Contain(line => line.TrimStart().StartsWith("Index Cond:") && line.Contains("((data ->> 'Status'::text))::integer"),
            "the Status cast in the filter has to be served as an index condition");
    }

    /// <summary>The plan of reading the runs that pass the filter, with sequential scans switched off.</summary>
    private async Task<List<string>> PlanWithoutSeqScanAsync(string filter, DateTimeOffset? now = null)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);

        await using (var off = conn.CreateCommand())
        {
            off.CommandText = "set local enable_seqscan = off";
            await off.ExecuteNonQueryAsync(Ct);
        }

        await using var explain = conn.CreateCommand();
        explain.CommandText = "explain select id from public.mt_doc_workflow_runs where " + filter;
        if (now is { } at)
        {
            explain.Parameters.Add(new Npgsql.NpgsqlParameter("now", at.ToUniversalTime()));
        }

        var plan = new List<string>();
        await using var reader = await explain.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            plan.Add(reader.GetString(0));
        }

        return plan;
    }

    /// <summary>
    /// Runs the body with every live host's hosted runner stopped, and starts them again afterwards.
    /// </summary>
    /// <remarks>
    /// For the tests that count passes, claims or scans. The hosted runners poll the same database,
    /// the fixture's and those of hosts earlier classes derived, and a run one of them claimed first
    /// would change every one of those counts. The collection is sequential, so no other test is
    /// waiting on them meanwhile.
    /// </remarks>
    private Task WithHostedRunnerPausedAsync(Func<Task> body) => _factory.WithWorkflowRunnersPausedAsync(body, Ct);

    private static DateTimeOffset ParkedUntil => DateTimeOffset.UtcNow.AddHours(1);

    private static string NewTenant() => $"fair-{Guid.NewGuid():N}"[..21];

    private WorkflowRunner NewRunner() => new(
        _factory.Services,
        _factory.Services.GetRequiredService<ILogger<WorkflowRunner>>(),
        _factory.Services.GetRequiredService<IConfiguration>(),
        _factory.Services.GetRequiredService<barakoCMS.Features.Workflows.WorkflowMetrics>());

    private static async Task DrainAsync(WorkflowRunner runner)
    {
        var polls = 0;
        while (await runner.RunOnceAsync(Ct))
        {
            (++polls).Should().BeLessThan(200, "the runner should drain rather than find work forever");
        }
    }

    private async Task<Guid> SeedAsync(
        string tenant,
        string actionType,
        DateTimeOffset createdAt,
        DateTimeOffset? nextAttemptAt,
        Guid? contentId = null,
        DateTimeOffset? heldUntil = null)
    {
        var run = new WorkflowRun
        {
            Id = Guid.NewGuid(),
            WorkflowDefinitionId = Guid.NewGuid(),
            WorkflowName = "Fair claim",
            ContentId = contentId ?? Guid.NewGuid(),
            ContentType = "article",
            TriggerEvent = "Published",
            TriggeringEventSequence = 1,
            CreatedAt = createdAt,
        };

        run.Actions.Add(new WorkflowActionAttempt
        {
            Ordinal = 0,
            ActionType = actionType,
            IdempotencyKey = $"{run.Id:N}-0",
            NextAttemptAt = nextAttemptAt,
        });

        run.Recompute();
        if (heldUntil is not null) run.NextDueAt = heldUntil;

        await using var session = Store.LightweightSession(tenant);
        session.Store(run);
        await session.SaveChangesAsync(Ct);

        return run.Id;
    }

    /// <summary>Takes the stored run back to the shape it had before NextDueAt was kept.</summary>
    private async Task RemoveNextDueAsync(Guid runId)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);

        await using (var strip = conn.CreateCommand())
        {
            strip.CommandText =
                $"update public.mt_doc_workflow_runs set data = data - 'NextDueAt' where id = '{runId}'";
            (await strip.ExecuteNonQueryAsync(Ct)).Should().Be(1);
        }

        await using var check = conn.CreateCommand();
        check.CommandText =
            $"select count(*) from public.mt_doc_workflow_runs where id = '{runId}' and jsonb_exists(data, 'NextDueAt')";
        Convert.ToInt64(await check.ExecuteScalarAsync(Ct)).Should().Be(0, "the stored run has to be without the field");
    }

    private async Task ExecuteSqlAsync(string sql)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);

        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1, "the statement is written for one run");
    }

    private async Task<WorkflowRun> LoadAsync(string tenant, Guid runId)
    {
        await using var session = Store.QuerySession(tenant);
        var run = await session.LoadAsync<WorkflowRun>(runId, Ct);

        run.Should().NotBeNull();
        run!.Actions.Should().HaveCount(1);
        return run;
    }

    /// <summary>The run once its action is neither waiting nor in flight, or as it stands after ten seconds.</summary>
    private async Task<WorkflowRun> SettledAsync(string tenant, Guid runId)
    {
        var run = await LoadAsync(tenant, runId);

        for (var i = 0; i < 100 && run.Actions[0].Status is AttemptStatus.Pending or AttemptStatus.Running; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
            run = await LoadAsync(tenant, runId);
        }

        return run;
    }
}
