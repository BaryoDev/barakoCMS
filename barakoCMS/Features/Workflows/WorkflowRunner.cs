using System.Diagnostics;
using JasperFx;
using barakoCMS.Features.Workflows.Callbacks;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Marten.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>How hard the runner tries, and how it backs off.</summary>
/// <remarks>
/// Internal, like everything under Features. These are the runner's own numbers rather than an
/// extension point, and making them public would freeze them as contract under section 6 for
/// nobody's benefit. Tests reach them through InternalsVisibleTo.
/// </remarks>
internal static class WorkflowRetryPolicy
{
    /// <summary>
    /// Attempts before an action is left Failed.
    /// </summary>
    /// <remarks>
    /// Bounded on purpose. A run that retries forever is a self-inflicted denial of service against
    /// a third party, who answers by rate-limiting or banning the account, which takes down every
    /// other integration pointed at them.
    /// </remarks>
    public const int MaxAttempts = 5;

    /// <summary>How long a node may hold an attempt before another may take it.</summary>
    /// <remarks>
    /// Long enough that a slow provider does not lose its lease mid-call, short enough that a node
    /// which died does not strand work for long. Nothing has to notice the death: the lease simply
    /// stops being honoured.
    /// </remarks>
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(5);

    /// <summary>Exponential with jitter, so a provider that failed for everyone is not retried by everyone at once.</summary>
    public static TimeSpan Backoff(int attempts, Random random)
    {
        var seconds = Math.Min(Math.Pow(2, Math.Max(attempts, 1)) * 5, 600);
        var jitter = random.NextDouble() * seconds * 0.25;
        return TimeSpan.FromSeconds(seconds + jitter);
    }
}

/// <summary>
/// Executes queued workflow actions outside the projection, a bounded number at a time.
/// </summary>
/// <remarks>
/// The projection decides and records; this does the I/O. That is the whole point of #329: an
/// action that posts to three third parties used to hold a Marten daemon shard for the duration,
/// so a slow provider stalled workflow processing for every tenant and a hanging one stopped it.
///
/// Actions of different runs may be in flight together, up to <see cref="ConcurrencyKey"/> on this
/// node. Actions of one run never are: the next one cannot be claimed until the one before it has
/// recorded its outcome or lost its lease.
/// </remarks>
internal sealed partial class WorkflowRunner(
    IServiceProvider services,
    ILogger<WorkflowRunner> logger,
    IConfiguration config,
    WorkflowMetrics metrics) : BackgroundService
{
    internal static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);

    internal const int CandidatesPerPass = 20;

    public const string ConcurrencyKey = "Workflows:RunnerConcurrency";

    /// <summary>One action at a time per node, as it was before the setting existed.</summary>
    public const int DefaultConcurrency = 1;

    /// <summary>
    /// A pass reads <see cref="CandidatesPerPass"/> runs per tenant, so one tenant could not fill
    /// more slots than that.
    /// </summary>
    public const int MaxConcurrency = CandidatesPerPass;

    private readonly string _node = NodeId(Environment.MachineName);

    /// <summary>What this runner writes into <c>LeasedBy</c>. Fixed for the life of the runner.</summary>
    internal string Node => _node;

    /// <summary>The longest <see cref="WorkflowActionAttempt.LeasedBy"/> a runner writes.</summary>
    internal const int MaxNodeIdLength = 40;

    /// <summary>
    /// The machine name, cut to what fits, a dash and a new guid: at most
    /// <see cref="MaxNodeIdLength"/> characters for any name, an empty one included.
    /// </summary>
    /// <remarks>
    /// The name is cut and the guid never is. The guid is what tells two runners on one machine
    /// apart, so cutting the whole string at 40 gave every runner on a host with a long name the
    /// same id, and on a host with a short one threw before the runner existed.
    /// </remarks>
    internal static string NodeId(string? machineName)
    {
        var unique = Guid.NewGuid().ToString("N");
        var name = machineName ?? string.Empty;
        var room = MaxNodeIdLength - unique.Length - 1;

        return $"{(name.Length <= room ? name : name[..room])}-{unique}";
    }
    private readonly int _concurrency = ReadConcurrency(config);

    private string[]? _partitions;
    private long _scannedAt;
    private string? _lastServed;

    /// <summary>How many times this runner has listed the partitions.</summary>
    internal int PartitionScans { get; private set; }

    /// <summary>Where this runner counts what it does. A test gives it a registry of its own.</summary>
    internal WorkflowMetrics Metrics => metrics;

    public const string BacklogIntervalKey = "Workflows:BacklogIntervalSeconds";

    public const int DefaultBacklogIntervalSeconds = 30;

    public const int MaxBacklogIntervalSeconds = 3600;

    /// <summary>How long one count of the due runs may take before it is given up.</summary>
    internal static readonly TimeSpan BacklogBudget = TimeSpan.FromSeconds(10);

    /// <summary>The least time between two warnings while the count keeps failing.</summary>
    internal static readonly TimeSpan BacklogWarnEvery = TimeSpan.FromMinutes(5);

    private readonly TimeSpan? _backlogEvery = ReadBacklogInterval(config);
    private long? _backlogMeasuredAt;
    private int _backlogFailures;
    private long _backlogWarnedAt;

    /// <summary>The least time between two counts of the due runs. Null when the count is switched off.</summary>
    /// <remarks>Refused out of range, for the reason <see cref="ReadConcurrency"/> gives.</remarks>
    internal static TimeSpan? ReadBacklogInterval(IConfiguration config)
    {
        var seconds = config.GetValue(BacklogIntervalKey, DefaultBacklogIntervalSeconds);

        if (seconds is < 0 or > MaxBacklogIntervalSeconds)
        {
            throw new InvalidOperationException(
                $"{BacklogIntervalKey} must be between 0 and {MaxBacklogIntervalSeconds}, and is {seconds}. "
              + "It is how many seconds pass between two counts of the due workflow runs, and 0 switches the count off.");
        }

        return seconds == 0 ? null : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>How many actions of different runs this node may have in flight at once.</summary>
    /// <remarks>
    /// Refused out of range, not clamped. Every action is a call to a third party, so the number is
    /// how hard one node may hit a provider, and a typing mistake should stop the host from starting
    /// instead of quietly becoming some other number.
    /// </remarks>
    internal static int ReadConcurrency(IConfiguration config)
    {
        var value = config.GetValue(ConcurrencyKey, DefaultConcurrency);

        if (value is < 1 or > MaxConcurrency)
        {
            throw new InvalidOperationException(
                $"{ConcurrencyKey} must be between 1 and {MaxConcurrency}, and is {value}. "
              + "It is how many workflow actions one node runs at once. For more than that, add nodes.");
        }

        return value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Workflows:RunnerEnabled", true))
        {
            logger.LogInformation("Workflows:RunnerEnabled is off, so queued workflow actions will not run.");
            return;
        }

        // Nothing here may throw out of the loop. A BackgroundService that faults stops for the
        // lifetime of the process, and the symptom is workflows quietly never running again, which
        // is the state this whole feature exists to make impossible.
        while (!stoppingToken.IsCancellationRequested)
        {
            var did = false;

            try
            {
                did = await RunOnceAsync(stoppingToken);
                Metrics.PassCompleted(DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The workflow runner failed a pass and will try again");
            }

            await MeasureBacklogWhenDueAsync(stoppingToken);

            if (!did)
            {
                try
                {
                    await Task.Delay(Idle, stoppingToken);
                }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>
    /// Claims attempts up to the bound, runs them together and waits for all of them. Returns
    /// whether there was anything to do.
    /// </summary>
    /// <remarks>
    /// The partition list is kept between passes for up to <see cref="Idle"/>, so draining a backlog
    /// does not scan for partitions once per action. A pass that finds nothing in a kept list scans
    /// again before it reports idle, so false always means a fresh scan found nothing due.
    /// </remarks>
    internal async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

        var fresh = _partitions is null || Stopwatch.GetElapsedTime(_scannedAt) >= Idle;
        if (fresh) await ScanPartitionsAsync(store, ct);

        if (await RunDueAsync(store, ct)) return true;
        if (fresh) return false;

        await ScanPartitionsAsync(store, ct);
        return await RunDueAsync(store, ct);
    }

    private async Task ScanPartitionsAsync(IDocumentStore store, CancellationToken ct)
    {
        var listed = await TenantPartitions.ListAsync(store, config, PartitionsWithWorkSql, ct);

        // Sorted, because Postgres promises no order and the rotation below needs a stable one.
        _partitions = listed.OrderBy(slug => slug, StringComparer.Ordinal).ToArray();
        _scannedAt = Stopwatch.GetTimestamp();
        PartitionScans++;
    }

    /// <summary>What one pass has taken so far.</summary>
    /// <remarks>
    /// Made by the pass and handed down, never kept on the runner, so two passes on one runner
    /// cannot share one. Only the claiming loop of its pass reads or writes it. The actions it
    /// starts are handed what they need and never touch it.
    /// </remarks>
    private sealed class Pass(int slots, string[] partitions)
    {
        public int Free = slots;

        /// <summary>The partitions this pass visits, in the order of the kept list.</summary>
        public readonly string[] Partitions = partitions;

        public readonly List<Task> Running = [];

        /// <summary>The due runs of each tenant asked so far, less the ones already offered.</summary>
        public readonly Dictionary<string, Queue<Guid>> Due = new(StringComparer.Ordinal);
    }

    /// <summary>A run that took a slot. With no attempt, it was cancelled in place of being claimed.</summary>
    /// <param name="Run">The run as the claim saved it.</param>
    /// <param name="Attempt">The attempt claimed, or null when the run was cancelled instead.</param>
    /// <param name="Undo">Whether what was claimed is the attempt's compensation and not the action itself.</param>
    /// <param name="Notify">Whether the failure handlers are still to be told, off the claiming path.</param>
    private sealed record Claim(WorkflowRun Run, WorkflowActionAttempt? Attempt, bool Undo = false, bool Notify = false);

    /// <summary>
    /// Fills the slots of one pass, a round of the tenants at a time, then waits for what it started.
    /// </summary>
    /// <remarks>
    /// A round gives each tenant at most one slot, so a tenant with a long queue gets a second one
    /// only after the round has been past every other tenant with work. The rounds stop when the
    /// slots are full or a round took none.
    ///
    /// Everything started is awaited here, also when claiming throws, so no action outlives the
    /// pass that started it and the bound holds from one pass to the next.
    /// </remarks>
    private async Task<bool> RunDueAsync(IDocumentStore store, CancellationToken ct)
    {
        // Asked every pass, not kept with the list, so work that became due since the last scan is seen.
        var due = await WithDueWorkAsync(store, _partitions!, DateTimeOffset.UtcNow, ct);
        var pass = new Pass(_concurrency, due.ToArray());

        try
        {
            int before;

            do
            {
                before = pass.Free;
                await ClaimRoundAsync(store, pass, ct);
            }
            while (pass.Free > 0 && pass.Free < before);
        }
        finally
        {
            await Task.WhenAll(pass.Running);
        }

        return pass.Free < _concurrency;
    }

    /// <summary>
    /// One round over the kept partitions, starting after the one served last.
    /// </summary>
    /// <remarks>
    /// Always starting from the top let a tenant that sorts early and always has work keep every
    /// tenant after it waiting.
    ///
    /// A tenant that throws is logged and passed over for the rest of the pass. The next pass
    /// starts after it, the same as after a tenant that was served, or one run that cannot be read
    /// would be where every pass starts and ends.
    /// </remarks>
    private async Task ClaimRoundAsync(IDocumentStore store, Pass pass, CancellationToken ct)
    {
        var partitions = pass.Partitions;
        var start = 0;

        if (_lastServed is not null)
        {
            start = Array.FindIndex(partitions, slug => string.CompareOrdinal(slug, _lastServed) > 0);
            if (start < 0) start = 0;
        }

        for (var i = 0; i < partitions.Length && pass.Free > 0; i++)
        {
            var tenantId = partitions[(start + i) % partitions.Length];

            try
            {
                if (await RunDueInAsync(store, tenantId, pass, ct))
                {
                    _lastServed = tenantId;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastServed = tenantId;
                pass.Due[tenantId] = new();
                logger.LogError(ex,
                    "The workflow runner failed in tenant {Tenant} and went on to the next",
                    barakoCMS.Infrastructure.Logging.LogSafe.Value(tenantId));
            }
        }
    }

    /// <summary>Gives one tenant the next free slot, if it has a run that takes it.</summary>
    /// <remarks>
    /// A tenant's due runs are read once per pass and kept, so a later round does not query again
    /// and a run is offered at most once per pass.
    ///
    /// The action starts on the pool as soon as it is claimed, so its lease is not spent waiting
    /// for the other slots to fill, and a handler that works before its first await does not hold
    /// up the claiming.
    /// </remarks>
    private async Task<bool> RunDueInAsync(IDocumentStore store, string tenantId, Pass pass, CancellationToken ct)
    {
        if (!pass.Due.TryGetValue(tenantId, out var due))
        {
            due = new Queue<Guid>(await DueRunsAsync(store, tenantId, ct));
            pass.Due[tenantId] = due;
        }

        while (due.TryDequeue(out var runId))
        {
            var claim = await TryClaimAsync(store, runId, tenantId, ct);
            if (claim is null) continue;

            pass.Free--;

            if (claim.Attempt is { } attempt)
            {
                var run = claim.Run;
                var undo = claim.Undo;
                pass.Running.Add(Task.Run(
                    () => RunClaimedAsync(store, run, attempt, undo, tenantId, ct), CancellationToken.None));
                Metrics.Claimed();
            }
            else
            {
                Metrics.Finished(claim.Run.Status, tenantId);
                if (claim.Notify) pass.Running.Add(Task.Run(() => NotifyEndedAsync(store, claim.Run, tenantId, ct), CancellationToken.None));
            }

            return true;
        }

        return false;
    }

    /// <summary>The oldest runs of one tenant that can be claimed now.</summary>
    private static async Task<IReadOnlyList<Guid>> DueRunsAsync(IDocumentStore store, string tenantId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;

        await using var query = store.QuerySession(tenantId);

        // Due-ness is in the query so the twenty are twenty runs that can be claimed. A run stored
        // before NextDueAt was kept has none and is read as due; TryClaimAsync decides.
        //
        // Not indexed. Marten writes the null test on the raw JSON value and the comparison on
        // mt_immutable_timestamptz of it, and Postgres uses an index for an OR only when every arm
        // matches one. The null arm has to stay while an older node can still write a run without
        // the value, so an index on the comparison alone would be maintained and never read.
        return await query.Query<WorkflowRun>()
            .Where(DueAt(now))
            .OrderBy(r => r.CreatedAt)
            .Take(CandidatesPerPass)
            .Select(r => r.Id)
            .ToListAsync(ct);
    }

    /// <summary>The runs a pass would be offered at this moment.</summary>
    /// <remarks>One expression for the claim and for the count, so the count is of what the claim reads.</remarks>
    /// <remarks>Only the runs routed to this runner: a run whose workflow names another executor is that executor's.</remarks>
    private static System.Linq.Expressions.Expression<Func<WorkflowRun, bool>> DueAt(DateTimeOffset now) =>
        WorkflowExecutors.DueFor(WorkflowExecutors.BuiltIn, now);

    private async Task MeasureBacklogWhenDueAsync(CancellationToken ct)
    {
        if (_backlogEvery is not { } every) return;
        if (_backlogMeasuredAt is { } last && Stopwatch.GetElapsedTime(last) < every) return;

        _backlogMeasuredAt = Stopwatch.GetTimestamp();
        await MeasureBacklogAsync(ct);
    }

    /// <summary>
    /// Counts the runs that are due, and finds the oldest, in every partition the last scan listed.
    /// Never throws.
    /// </summary>
    /// <remarks>
    /// Called from the loop between passes, at most once every <see cref="BacklogIntervalKey"/>
    /// seconds, and never from a scrape. A scrape reads the last numbers.
    ///
    /// One count per partition, which reads what the due query of a pass reads, and one more read
    /// of one timestamp in a partition that has something due. It stops at
    /// <see cref="BacklogBudget"/>, so a slow database costs the passes that long and no longer.
    ///
    /// When it fails or runs out of time nothing is published: the gauges keep the last numbers and
    /// the time they were measured, which is how a reader tells they are old. Part of a count would
    /// read as a backlog that shrank. On a node where it has never succeeded the gauges are not
    /// published at all.
    /// </remarks>
    /// <returns>Whether new numbers were published.</returns>
    internal async Task<bool> MeasureBacklogAsync(CancellationToken ct)
    {
        if (_partitions is not { } partitions) return false;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(BacklogBudget);

        try
        {
            using var scope = services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();

            var now = DateTimeOffset.UtcNow;
            var due = 0;
            DateTimeOffset? oldest = null;

            foreach (var tenantId in await WithDueWorkAsync(store, partitions, now, budget.Token))
            {
                await using var query = store.QuerySession(tenantId);

                var waiting = await query.Query<WorkflowRun>().Where(DueAt(now)).CountAsync(budget.Token);
                if (waiting == 0) continue;

                due += waiting;

                var first = await query.Query<WorkflowRun>()
                    .Where(DueAt(now))
                    .OrderBy(r => r.CreatedAt)
                    .Take(1)
                    .Select(r => r.CreatedAt)
                    .ToListAsync(budget.Token);

                if (first.Count > 0 && (oldest is null || first[0] < oldest))
                {
                    oldest = first[0];
                }
            }

            Metrics.Backlog(due, oldest is { } queuedAt ? now - queuedAt : TimeSpan.Zero, now);
            _backlogFailures = 0;
            return true;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                NoteBacklogFailure(budget.IsCancellationRequested
                    ? $"it took longer than {BacklogBudget.TotalSeconds:0} seconds"
                    : ex.GetType().Name);
            }

            return false;
        }
    }

    /// <summary>Warns that the count failed: on the first failure in a row, then at most every <see cref="BacklogWarnEvery"/>.</summary>
    /// <remarks>
    /// The count is tried again every interval, so a database that stays slow would otherwise write
    /// the same line for as long as it does. No exception is logged: the type says which kind of
    /// failure it is, and a message can quote what the database was asked.
    /// </remarks>
    /// <returns>Whether a line was written.</returns>
    internal bool NoteBacklogFailure(string reason)
    {
        _backlogFailures++;

        if (_backlogFailures > 1 && Stopwatch.GetElapsedTime(_backlogWarnedAt) < BacklogWarnEvery) return false;

        _backlogWarnedAt = Stopwatch.GetTimestamp();
        logger.LogWarning(
            "The workflow runner could not count the due runs ({Reason}), {Failures} time(s) in a row. "
          + "The backlog gauges are not updated until a count succeeds",
            reason, _backlogFailures);

        return true;
    }

    private Task<IReadOnlyList<string>> WithDueWorkAsync(
        IDocumentStore store, IReadOnlyList<string> partitions, DateTimeOffset now, CancellationToken ct) =>
        TenantPartitions.NarrowToDueAsync(store, config, partitions, PartitionsWithDueWorkSql, now, logger, ct);

    /// <summary>The partitions holding a run that <see cref="DueAt"/> matches at <c>@now</c>, whoever its executor is.</summary>
    /// <remarks>
    /// Asked on every pass, so it steps through the (Status, tenant) index from one tenant with unfinished
    /// runs to the next and stops at the first due run of each. A long queue in one tenant costs one step.
    /// Finished runs are never read.
    ///
    /// Status and tenant are compared as a pair, and each step is ordered with a limit, on purpose. With
    /// plain equality the planner can pick the primary key instead and read finished runs to find the next
    /// tenant, and without the limit it overestimates the query enough to compile it on every pass.
    ///
    /// The due test is the one of <see cref="DueAt"/>: a run with no NextDueAt is due when Pending or
    /// Running, and a parked one only when its time has passed.
    /// </remarks>
    internal const string PartitionsWithDueWorkSql =
        """
        with recursive held(status, tenant_id, top) as (
            select f.status, f.tenant_id, v.top
            from (values (0, 1), (6, 6)) v(low, top)
            cross join lateral (
                select (r.data ->> 'Status')::integer as status, r.tenant_id
                from public.mt_doc_workflow_runs r
                where (r.data ->> 'Status')::integer between v.low and v.top
                order by 1, 2 limit 1) f
            union all
            select n.status, n.tenant_id, h.top
            from held h
            cross join lateral (
                select (r.data ->> 'Status')::integer as status, r.tenant_id
                from public.mt_doc_workflow_runs r
                where ((r.data ->> 'Status')::integer, r.tenant_id) > (h.status, h.tenant_id)
                    and (r.data ->> 'Status')::integer <= h.top
                order by 1, 2 limit 1) n
        )
        select distinct h.tenant_id from held h
        where (
            select true from public.mt_doc_workflow_runs r
            where ((r.data ->> 'Status')::integer, r.tenant_id) >= (h.status, h.tenant_id)
                and ((r.data ->> 'Status')::integer, r.tenant_id) <= (h.status, h.tenant_id)
                and ((r.data ->> 'NextDueAt')::timestamptz <= @now
                    or (h.status in (0, 1) and (r.data ->> 'NextDueAt') is null))
            order by (r.data ->> 'Status')::integer, r.tenant_id limit 1)
        """;

    /// <summary>
    /// The partitions that actually hold unfinished work, when the rows can be asked directly.
    /// </summary>
    /// <remarks>
    /// Rows rather than the registry, which is what ScheduledContentService reads. The registry is
    /// the right source for a sweep that orders every tenant looking for something to do; it is the
    /// wrong one for draining a queue, because a partition it does not list would never execute and
    /// nothing would say so. Asking the rows themselves cannot miss one.
    ///
    /// Only with database tenancy off. With it on, <see cref="TenantPartitions"/> reads the registry
    /// instead, including inactive tenants, and the due query in <see cref="RunOnceAsync"/> is what
    /// skips a partition with nothing to do.
    ///
    /// The cast in the filter is the expression the Status index is declared on, so the index can
    /// serve it.
    /// </remarks>
    internal const string PartitionsWithWorkSql =
        "select distinct tenant_id from public.mt_doc_workflow_runs where " + UnfinishedFilter;

    // 0 Pending, 1 Running, 6 Parked. A parked run is work only once its deadline has passed
    // (NextDueAt is the deadline), so a tenant whose runs are all waiting far ahead is not listed on
    // every pass. A condition that resumes a run puts it back to Pending, which is listed.
    internal const string UnfinishedFilter =
        "((data ->> 'Status')::integer in (0, 1) "
        + "or ((data ->> 'Status')::integer = 6 and (data ->> 'NextDueAt')::timestamptz <= now()))";

    /// <summary>Claims the next due attempt of one run, or cancels what a stopped run has left.</summary>
    /// <returns>Null when nothing was written, which leaves the slot for the next run.</returns>
    private async Task<Claim?> TryClaimAsync(
        IDocumentStore store, Guid runId, string tenantId, CancellationToken ct, bool ignoreBackoff = false)
    {
        // The claim is its own transaction. Optimistic concurrency on the run is what stops two
        // nodes taking the same attempt: both load it, both write, and the second is refused. A lock
        // would serialise every node onto one attempt at a time, which is the shape the scheduler
        // needs and the wrong one here.
        await using (var session = store.LightweightSession(tenantId))
        {
            var run = await session.LoadAsync<WorkflowRun>(runId, ct);
            if (run is null) return null;

            if (run.CancelledAt is not null || await IsSwitchedOffAsync(session, run.WorkflowDefinitionId, ct))
            {
                return await CancelRemainingAsync(session, run, ct) ? new Claim(run, null) : null;
            }

            var (due, undone) = ChooseIgnoringBackoff(run, ignoreBackoff);
            var claimed = due ?? await WokenAsync(session, run, tenantId, ct);
            if (claimed is null && (undone ?? run.NextCompensation(DateTimeOffset.UtcNow)) is { Compensation: not null } undoing)
            {
                return await ClaimUndoAsync(session, run, undoing, tenantId, ct);
            }

            if (claimed is null)
            {
                await RecordNextDueAsync(session, run, ct);
                return null;
            }

            if (claimed.Status == AttemptStatus.Running
                && await TakeOverAsync(session, run, claimed, tenantId, ct) is { } ended) return ended ? new Claim(run, null, Notify: true) : null;

            // A parked step whose deadline has passed, or whose next poll has come due. Resuming it and
            // claiming it are one write, so a condition that resumes the run at the same moment, or
            // another node, is the second writer and is refused below, and the step runs once.
            if (claimed.Status == AttemptStatus.Parked)
            {
                var claimedAt = DateTimeOffset.UtcNow;
                run.Resume(claimed, ClaimReason(claimed.Wait, claimedAt), claimedAt);
            }

            claimed.Status = AttemptStatus.Running;
            claimed.LeasedBy = _node;
            claimed.LeaseExpiresAt = DateTimeOffset.UtcNow.Add(WorkflowRetryPolicy.LeaseDuration);
            run.Recompute();
            session.Update(run);

            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ConcurrencyConflict.Is(ex))
            {
                // Another node got there first. Not an error, and not worth a log line at warning:
                // it is the mechanism working.
                return null;
            }

            return new Claim(run, claimed);
        }
    }

    /// <summary>
    /// Why a claim takes a parked step: its deadline passed, which ends the wait, or a poll came due before it.
    /// Only a wait that polls is ever claimed for a poll.
    /// </summary>
    internal static WorkflowResume ClaimReason(WorkflowWait? wait, DateTimeOffset now) =>
        wait is { Poll: not null } && wait.Deadline > now ? WorkflowResume.Poll : WorkflowResume.TimedOut;

    /// <summary>
    /// A run a signal marked due before the deadline of its parked step (<c>WorkflowWaits</c> hands the
    /// runs past its batch, and the ones it failed on, to the runner that way). The trigger is asked, and
    /// a wait that is met is resumed in the claim's own write.
    /// </summary>
    /// <remarks>
    /// When a step ahead of the resumed one holds it back, the resume is saved alone and the step is
    /// claimed when its turn comes. A wait that is not met, or a trigger that cannot answer, returns
    /// null, and the claim writes the deadline back as the run's next due time.
    /// </remarks>
    /// <returns>The attempt to claim, or null.</returns>
    private async Task<WorkflowActionAttempt?> WokenAsync(IDocumentSession session, WorkflowRun run, string tenantId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (!MarkedBySignal(run, now)) return null;

        var parked = run.Actions.First(a => a.Status == AttemptStatus.Parked);
        if (!await IsMetAsync(parked.Wait!, run.Id, tenantId, ct) || !run.Resume(parked, WorkflowResume.ConditionMet, now)) return null;

        if (NextDue(run) is { } next) return next;

        session.Update(run);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            // Another writer got there first. The wait is still the deadline's to end.
        }

        return null;
    }

    /// <summary>
    /// Whether a signal marked this run due: its stored next due time has passed and neither the deadline of its
    /// parked step nor its next poll has. Nothing else gives a parked step a due time before then, so a poll that
    /// has come due is never read as a signal.
    /// </summary>
    internal static bool MarkedBySignal(WorkflowRun run, DateTimeOffset now) =>
        run.NextDueAt <= now
        && run.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait is { ResumedBy: null } wait
        && wait.DueAt() > now;

    /// <summary>Asks the wait's trigger whether it is met. False when there is no trigger or it fails, which is logged.</summary>
    private async Task<bool> IsMetAsync(WorkflowWait wait, Guid runId, string tenantId, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScopeForTenant(tenantId);
            var trigger = scope.ServiceProvider.GetServices<IWorkflowWaitTrigger>()
                .FirstOrDefault(t => string.Equals(t.Kind, wait.Kind, StringComparison.Ordinal));

            return trigger is not null && await trigger.IsMetAsync(wait, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check the wait of run {RunId}, which a signal marked due. It waits for its deadline", runId);
            return false;
        }
    }

    /// <summary>Claims the undo of one action. A lapsed undo is counted and ended the way a lapsed attempt is.</summary>
    private async Task<Claim?> ClaimUndoAsync(
        IDocumentSession session, WorkflowRun run, WorkflowActionAttempt undoing, string tenantId, CancellationToken ct)
    {
        var undo = undoing.Compensation!;
        var now = DateTimeOffset.UtcNow;
        var ended = false;

        if (undo.Status == CompensationStatus.Running)
        {
            undo.Attempts++;
            undo.Takeovers++;
            ended = undo.Attempts >= WorkflowRetryPolicy.MaxAttempts || !await HonoursKeyAsync(tenantId, undoing.Compensate?.Type ?? string.Empty);
        }

        if (ended)
        {
            undo.Status = CompensationStatus.Unknown;
            undo.Error = "The node running this undo stopped before it recorded an outcome, so it is not known whether it finished.";
            undo.LeasedBy = null;
            undo.LeaseExpiresAt = null;
            undo.NextAttemptAt = null;
            undo.CompletedAt = now;
        }
        else
        {
            undo.Status = CompensationStatus.Running;
            undo.LeasedBy = _node;
            undo.LeaseExpiresAt = now.Add(WorkflowRetryPolicy.LeaseDuration);
        }

        run.Recompute();
        session.Update(run);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            return null;
        }

        if (!ended) return new Claim(run, undoing, Undo: true);

        Metrics.Recorded(undoing.Compensate?.Type ?? string.Empty, true, AttemptStatus.Unknown, 0, tenantId);
        return new Claim(run, null, Notify: true);
    }

    /// <summary>
    /// Counts the try a lapsed lease lost, and ends the attempt as unknown when it must not run again.
    /// </summary>
    /// <remarks>
    /// The lost try may have done its work. It stops at the attempt cap, so an action that keeps
    /// killing its node is not run for ever, and it stops when the action cannot absorb a second run
    /// with the same key, since for a message that is a second send. A person can run it by hand.
    /// </remarks>
    /// <returns>Null when the attempt goes on to run, otherwise whether the ending was written.</returns>
    private async Task<bool?> TakeOverAsync(
        IDocumentSession session, WorkflowRun run, WorkflowActionAttempt lapsed, string tenantId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        lapsed.Attempts++;
        lapsed.Takeovers++;
        lapsed.RecordAttempt(new WorkflowAttemptEntry
        {
            Number = lapsed.Attempts,
            StartedAt = (lapsed.LeaseExpiresAt ?? now) - WorkflowRetryPolicy.LeaseDuration,
            FinishedAt = now,
            Outcome = AttemptStatus.Unknown,
            Error = "The node running this attempt stopped before it recorded an outcome.",
        });

        if (lapsed.Attempts < WorkflowRetryPolicy.MaxAttempts && (IsPollTick(lapsed) || await HonoursKeyAsync(tenantId, lapsed.ActionType)))
        {
            return null;
        }

        lapsed.Status = AttemptStatus.Unknown;
        lapsed.Error = "The node running this attempt stopped before it recorded an outcome, so it is not known whether it finished.";
        lapsed.LeasedBy = null;
        lapsed.LeaseExpiresAt = null;
        lapsed.NextAttemptAt = null;
        lapsed.CompletedAt = now;
        run.HaltAfter(lapsed, now);
        run.Recompute();
        session.Update(run);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            return false;
        }

        Metrics.Recorded(lapsed.ActionType, true, lapsed.Status, 0, tenantId);
        if (WorkflowMetrics.HaltedTheRun(run, lapsed)) Metrics.Halted(tenantId);
        return true;
    }

    /// <summary>
    /// Whether the attempt is the call a poll that came due makes. A poll only reads, so it is run again when its
    /// node stopped, which costs one poll and not the wait.
    /// </summary>
    private static bool IsPollTick(WorkflowActionAttempt attempt) =>
        attempt.Wait is { ResumedBy: WorkflowResume.Poll, Poll: not null };

    /// <summary>Tells the failure handlers of a run a takeover ended. Never throws: it is awaited at the end of the pass.</summary>
    private async Task NotifyEndedAsync(IDocumentStore store, WorkflowRun run, string tenantId, CancellationToken ct)
    {
        try
        {
            await using var session = store.LightweightSession(tenantId);
            await NotifyOnFailureAsync(session, run, tenantId, ct);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException) logger.LogError(ex, "Could not report the failure of run {RunId}", run.Id);
        }
    }

    /// <summary>Whether the action for a type absorbs a second run with the same key. An unbuilt one is run, to be refused as usual.</summary>
    private async Task<bool> HonoursKeyAsync(string tenantId, string actionType)
    {
        try
        {
            using var scope = services.CreateScopeForTenant(tenantId);
            await using var handlers = WorkflowActionSet.Build(scope.ServiceProvider, logger);
            return handlers.Find(actionType)?.HonoursIdempotencyKey ?? true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read whether action {ActionType} honours its key, so it is not rerun.", actionType);
            return false;
        }
    }

    /// <summary>Executes one claimed attempt and records how it went. Never throws.</summary>
    /// <remarks>
    /// It runs beside the other attempts of its pass, so whatever goes wrong here is logged and ends
    /// here. Thrown on, it would be the pass that failed, with the other outcomes unread. The
    /// attempt is left Running under its lease, and is taken again when the lease ends.
    /// </remarks>
    private async Task RunClaimedAsync(
        IDocumentStore store, WorkflowRun run, WorkflowActionAttempt claimed, bool undo, string tenantId, CancellationToken ct)
    {
        try
        {
            await ExecuteAndRecordAsync(store, run, claimed, undo, tenantId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The host is stopping.
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "The workflow runner failed on run {RunId} action {Ordinal} in tenant {Tenant}",
                run.Id, claimed.Ordinal, barakoCMS.Infrastructure.Logging.LogSafe.Value(tenantId));
        }
    }

    private async Task ExecuteAndRecordAsync(
        IDocumentStore store, WorkflowRun run, WorkflowActionAttempt claimed, bool undo, string tenantId, CancellationToken ct)
    {
        var outcome = await ExecuteAsync(store, run, claimed, undo, tenantId, ct);
        await RecordTwiceAsync(store, run.Id, tenantId, claimed, undo, outcome, ct);
    }

    /// <summary>Writes one attempt's outcome, and reads the run again once when the first save was refused.</summary>
    private async Task RecordTwiceAsync(
        IDocumentStore store, Guid runId, string tenantId, WorkflowActionAttempt claimed, bool undo, Outcome outcome, CancellationToken ct)
    {
        // Twice, because a cancel or a delete may write the run between the read and the save here.
        // Either leaves this attempt Running under this node's lease, so a second read can still
        // record what happened. Left unrecorded on a stopped run, the attempt is never run again,
        // and an action that completed would read as one nobody knows the outcome of.
        if (!await RecordAsync(store, runId, tenantId, claimed, undo, outcome, ct)
            && !await RecordAsync(store, runId, tenantId, claimed, undo, outcome, ct))
        {
            // The outcome is lost. On a run nobody stopped the lease expires and the attempt runs
            // again, which is why the idempotency key is stable across attempts rather than
            // generated per try. On a stopped run it is marked Unknown when the lease ends.
            logger.LogWarning("Could not record the outcome of run {RunId} action {Ordinal}", runId, claimed.Ordinal);
        }
    }

    /// <summary>Writes one attempt's outcome onto the run as it is stored now.</summary>
    /// <returns>
    /// False when the save was refused because the run was written in between. True otherwise,
    /// which includes there being nothing to write: the run or the attempt gone, or the lease lost.
    /// </returns>
    private async Task<bool> RecordAsync(
        IDocumentStore store, Guid runId, string tenantId, WorkflowActionAttempt claimed, bool undo, Outcome outcome, CancellationToken ct)
    {
        await using (var session = store.LightweightSession(tenantId))
        {
            var latest = await session.LoadAsync<WorkflowRun>(runId, ct);
            if (latest is null) return true;

            var attempt = latest.Actions.FirstOrDefault(a => a.Ordinal == claimed.Ordinal);
            if (attempt is null) return true;

            if (undo)
            {
                return await RecordUndoAsync(session, latest, attempt, outcome, ct);
            }

            // The lease has to still be ours. A handler that outlives its lease lets another node
            // reclaim the attempt and start it again, and this block would then write the first
            // node's outcome over the second node's work and clear a lease it does not hold. The
            // second node keeps running, finishes, and finds the attempt already terminal, so the
            // visible result is one action performed twice and one outcome recorded.
            //
            // Dropping the outcome is the right answer rather than a loss: the node that holds the
            // lease is the one whose result is current, and the idempotency key is stable across
            // attempts precisely so the duplicate call is absorbed downstream.
            if (attempt.Status != AttemptStatus.Running || attempt.LeasedBy != _node)
            {
                logger.LogWarning(
                    "Discarding the outcome of run {RunId} action {Ordinal}: the lease is now held by "
                  + "{Holder} and the attempt is {Status}. This node ran past its lease.",
                    runId, claimed.Ordinal, attempt.LeasedBy ?? "(nobody)", attempt.Status);

                return true;
            }

            outcome = await WithinWaitBoundAsync(session, attempt, outcome, ct);

            // A poll that parks the step again is not an attempt, so it is not counted as one.
            var polledAgain = outcome.Status == AttemptStatus.Parked && IsPollTick(attempt) && outcome.Wait?.Poll is not null;
            ApplyToRun(latest, attempt, outcome);
            session.Update(latest);
            await StoreOutboxAsync(session, outcome, ct);

            try
            {
                await session.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ConcurrencyConflict.Is(ex))
            {
                return false;
            }

            if (!polledAgain)
            {
                Metrics.Recorded(attempt.ActionType, outcome.Registered, attempt.Status, outcome.ElapsedMs, tenantId);
            }

            Metrics.Finished(latest.Status, tenantId);

            if (WorkflowMetrics.HaltedTheRun(latest, attempt)) Metrics.Halted(tenantId);
            await NotifyOnFailureAsync(session, latest, tenantId, ct);

            if (attempt.Status == AttemptStatus.Parked) await RecheckParkedAsync(runId, tenantId, ct);
        }

        return true;
    }

    /// <summary>
    /// Refuses a park that would take the tenant past <see cref="WorkflowWaitLimits.MaxWaitingRunsKey"/>,
    /// recording the step as failed with the reason in place of the wait. The failure is retryable, so
    /// the step is tried again with the usual backoff, when another run may have stopped waiting.
    /// </summary>
    /// <remarks>
    /// Counted when the park is stored. Runs parking at the same moment can each see one place left,
    /// so the bound can be passed by as many runs as the runners work on at once, and no further.
    /// </remarks>
    private async Task<Outcome> WithinWaitBoundAsync(IQuerySession session, WorkflowActionAttempt attempt, Outcome outcome, CancellationToken ct)
    {
        // A callback wait was counted before its request went out, which is when it could still be refused.
        if (outcome.Status != AttemptStatus.Parked || outcome.Wait?.Kind == WorkflowWait.CallbackKind) return outcome;

        // A poll that parks again is a run already counted. Counting it again would fail a polling run at its
        // next tick because another run took the place it freed while the tick ran.
        if (IsPollTick(attempt) && outcome.Wait?.Poll is not null) return outcome;

        var limit = WorkflowWaitLimits.MaxWaitingRuns(config);
        var waiting = await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked, ct);

        if (waiting >= limit)
        {
            return new Outcome(AttemptStatus.Failed, WorkflowWaitLimits.AtTheBound(limit), outcome.ElapsedMs, Retryable: true);
        }

        if (outcome.Wait?.Poll is null) return outcome;

        var pollingLimit = WorkflowWaitLimits.MaxPollingRuns(config);
        var polling = await session.Query<WorkflowRun>().CountAsync(r => r.Status == RunStatus.Parked && r.ParkedPolling, ct);

        return polling < pollingLimit
            ? outcome
            : new Outcome(AttemptStatus.Failed, WorkflowWaitLimits.AtThePollingBound(pollingLimit), outcome.ElapsedMs, Retryable: true);
    }

    /// <summary>
    /// Asks the trigger of a run just parked whether its wait is already met, so what happened between
    /// the step's own check and the park being stored is not left to the deadline. Never throws.
    /// </summary>
    private async Task RecheckParkedAsync(Guid runId, string tenantId, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScopeForTenant(tenantId);
            await scope.ServiceProvider.GetRequiredService<WorkflowWaits>().ResumeIfMetAsync(runId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check whether the wait of run {RunId} is already met", runId);
        }
    }

    /// <summary>
    /// Tells each registered <see cref="barakoCMS.Modules.IWorkflowRunFailureHandler"/> when the run
    /// just ended badly. The outcome is already saved, so a handler that throws is logged and changes
    /// nothing about the run.
    /// </summary>
    private async Task NotifyOnFailureAsync(IDocumentSession session, WorkflowRun run, string tenantId, CancellationToken ct)
    {
        if (run.Status is not (RunStatus.Failed or RunStatus.PartiallyFailed))
            return;

        try
        {
            using var armed = barakoCMS.Infrastructure.Capture.ScratchRunMark.Arm(TenantScopes.SlugFor(tenantId));
            using var scope = services.CreateScopeForTenant(tenantId);
            var handlers = scope.ServiceProvider.GetServices<barakoCMS.Modules.IWorkflowRunFailureHandler>().ToList();
            if (handlers.Count == 0) return;

            var definition = await session.LoadAsync<WorkflowDefinition>(run.WorkflowDefinitionId, ct);
            var failure = new barakoCMS.Modules.WorkflowRunFailure(run, definition?.NotifyRoleOnFailure);
            foreach (var handler in handlers)
            {
                if (!handler.SafeInConfigTest && ConfigTestGate.InTest(scope.ServiceProvider))
                {
                    logger.LogInformation("Failure handler {Handler} was not run for run {RunId}: it does not say it is safe in a configuration test", handler.GetType().Name, run.Id);
                    continue;
                }

                try
                {
                    await handler.OnRunFailedAsync(failure, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "A failure handler {Handler} failed for run {RunId}", handler.GetType().Name, run.Id);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not report the failure of run {RunId}", run.Id);
        }
    }

    /// <summary>Puts one attempt's outcome on the run, with what it means for the rest of the run.</summary>
    private void ApplyToRun(WorkflowRun latest, WorkflowActionAttempt attempt, Outcome outcome)
    {
        Apply(attempt, outcome);

        // Stopped while this attempt was out. It ran, so its outcome is recorded as it
        // happened, and a failure that would have been queued again stays a failure.
        if (latest.CancelledAt is not null && attempt.Status == AttemptStatus.Pending)
        {
            attempt.Status = AttemptStatus.Failed;
            attempt.Retryable = true;
            attempt.NextAttemptAt = null;
            attempt.CompletedAt = DateTimeOffset.UtcNow;
        }

        // Stopped while the step was deciding to wait: it holds nothing to wait for any more.
        if (latest.CancelledAt is not null && attempt.Status == AttemptStatus.Parked)
        {
            attempt.Status = AttemptStatus.Cancelled;
            attempt.CompletedAt = DateTimeOffset.UtcNow;
        }

        // In the save that records the failure, so there is no moment where the failure is
        // stored and the actions after it can still be claimed.
        latest.HaltAfter(attempt, DateTimeOffset.UtcNow);

        // A halting action that failed for good rolls the run back, when the workflow declares
        // any compensation at all. One that declares none keeps what it always did, so its
        // halted action can still be retried. Unknown is not a failure and starts nothing: the
        // action may have arrived, and an operator decides whether to retry it or abandon.
        if (attempt.OnFailure == WorkflowFailurePolicy.Halt
            && attempt.Status == AttemptStatus.Failed
            && latest.CancelledAt is null
            && latest.DeclaresCompensation)
        {
            latest.StartCompensation(DateTimeOffset.UtcNow);
        }

        latest.Recompute();
    }

    /// <summary>Writes one compensation's outcome onto the run, under the same lease rule as an action.</summary>
    private async Task<bool> RecordUndoAsync(
        IDocumentSession session, WorkflowRun latest, WorkflowActionAttempt attempt, Outcome outcome, CancellationToken ct)
    {
        var undo = attempt.Compensation;

        if (undo is null || undo.Status != CompensationStatus.Running || undo.LeasedBy != _node)
        {
            logger.LogWarning(
                "Discarding the outcome of the compensation of run {RunId} action {Ordinal}: this node no longer holds its lease.",
                latest.Id, attempt.Ordinal);
            return true;
        }

        ApplyUndo(undo, outcome);

        if (latest.CancelledAt is not null && undo.Status == CompensationStatus.Pending)
        {
            undo.Status = CompensationStatus.Failed;
            undo.NextAttemptAt = null;
            undo.CompletedAt = DateTimeOffset.UtcNow;
        }

        latest.Recompute();
        session.Update(latest);
        await StoreOutboxAsync(session, outcome, ct);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            return false;
        }

        Metrics.Finished(latest.Status, session.TenantId);
        return true;
    }

    /// <summary>
    /// Adds the messages a successful action queued to the save that records it, and the messages of a step
    /// that parked, which is stored in the same save as its wait. A message already stored under the same
    /// id is left alone, so an attempt that ran twice queues once.
    /// </summary>
    private static async Task StoreOutboxAsync(IDocumentSession session, Outcome outcome, CancellationToken ct)
    {
        if (outcome.Status is not (AttemptStatus.Succeeded or AttemptStatus.Parked) || outcome.Outbox is not { Count: > 0 } messages)
        {
            return;
        }

        foreach (var message in messages)
        {
            if (await session.LoadAsync<OutboxMessage>(message.Id, ct) is null) session.Store(message);
        }
    }

    /// <summary>Whether the workflow a run belongs to has been switched off since the run was queued.</summary>
    /// <remarks>
    /// Asked at every claim, so a run stops between two of its actions too. A run whose definition
    /// is gone is not stopped here: deleting through the API cancels the queued runs itself, and a
    /// run stored with no definition behind it has always run.
    /// </remarks>
    internal static async Task<bool> IsSwitchedOffAsync(IQuerySession session, Guid workflowId, CancellationToken ct) =>
        await session.LoadAsync<WorkflowDefinition>(workflowId, ct) is { Enabled: false };

    /// <summary>
    /// Cancels what is left of a run that was stopped, or whose workflow is switched off, in place
    /// of claiming it.
    /// </summary>
    /// <remarks>
    /// The same optimistic write the claim makes. Refused, another node or the cancel endpoint wrote
    /// the run first, and the run is offered again on a later pass if anything of it is still due.
    /// </remarks>
    /// <returns>
    /// Whether the run was written. That counts as work done, so the pass ends and the next starts
    /// at once: a switched off workflow with a long queue is cleared without an idle wait every
    /// twenty runs, and without holding up the due runs behind it. Nothing written is not work, or a
    /// run with nothing left to cancel would be a pass that never ends.
    /// </returns>
    internal static async Task<bool> CancelRemainingAsync(IDocumentSession session, WorkflowRun run, CancellationToken ct)
    {
        var stopped = run.CancelledAt;
        var stored = run.NextDueAt;

        var moved = run.Cancel(DateTimeOffset.UtcNow);
        if (moved == 0 && run.CancelledAt == stopped && run.NextDueAt == stored) return false;

        session.Update(run);

        try
        {
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            // Another writer got there first, and its write stands.
            return false;
        }
    }

    /// <summary>
    /// Writes NextDueAt on a run the query offered that turned out not to be due.
    /// </summary>
    /// <remarks>
    /// Only a run stored without the value gets here in practice. Left alone it would be offered on
    /// every pass until its wait ran out, taking one of the slots a due run needs.
    /// </remarks>
    private static async Task RecordNextDueAsync(IDocumentSession session, WorkflowRun run, CancellationToken ct)
    {
        var stored = run.NextDueAt;
        run.Recompute();
        if (run.NextDueAt == stored) return;

        session.Update(run);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            // Another node wrote the run first, and its write carries the value.
        }
    }

    /// <summary>Whether a pass would take a slot for this run now: an attempt or an undo to claim, or a stop to apply.</summary>
    /// <remarks>
    /// The same tests as <see cref="TryClaimAsync"/>, in the same order. A due run that fails
    /// all of them is offered and passed over, never claimed. Three things only the claim can learn:
    /// a stopped run counts here even when nothing of it is left to cancel, where the claim writes
    /// nothing, a workflow switched off needs the database, so a run of one counts only when it
    /// has an attempt or an undo due, and a run a signal marked counts whether or not its wait turns
    /// out to be met, since the claim writes either way.
    /// </remarks>
    internal static bool CanClaim(WorkflowRun run) =>
        run.CancelledAt is not null
        || NextDue(run) is not null
        || MarkedBySignal(run, DateTimeOffset.UtcNow)
        || run.NextCompensation(DateTimeOffset.UtcNow) is { Compensation: not null };

    /// <summary>
    /// The attempt that should run next, or null.
    /// </summary>
    /// <remarks>
    /// Strictly in order, and only when everything before it has finished. "Post to Facebook, then
    /// email, then tweet" reads as a sequence and an operator who wrote it that way means it.
    ///
    /// A failed action does not stop the ones after it: they run and the run is marked
    /// PartiallyFailed. These are usually independent, and skipping the tweet because the mail
    /// server was down is a surprise nobody asked for. That choice is #329's recommendation and is
    /// recorded here rather than left to fall out of the loop.
    ///
    /// An action set to <see cref="WorkflowFailurePolicy.Halt"/> is the exception, for a chain where
    /// the later steps assume the earlier one worked. Nothing after it is claimed while it waits on
    /// a retry, and <see cref="WorkflowRun.HaltAfter"/> skips what is left once it fails for good.
    /// </remarks>
    private static WorkflowActionAttempt? NextDue(WorkflowRun run)
    {
        var now = DateTimeOffset.UtcNow;

        foreach (var attempt in run.Actions.OrderBy(a => a.Ordinal))
        {
            // Running and still leased belongs to somebody else. Running with an expired lease is a
            // node that died, and is fair game.
            if (attempt.Status == AttemptStatus.Running)
            {
                if (attempt.LeaseExpiresAt > now) return null;
                return attempt;
            }

            // Parked holds no lease. Nothing after it is offered while it waits, and once its deadline
            // has passed, or the poll that comes before it, it is the attempt to claim, with that as the reason.
            if (attempt.Status == AttemptStatus.Parked)
            {
                return attempt.Wait is { } wait && wait.DueAt() > now ? null : attempt;
            }

            if (attempt.Status != AttemptStatus.Pending) continue;

            if (attempt.NextAttemptAt is { } due && due > now)
            {
                if (attempt.OnFailure == WorkflowFailurePolicy.Halt) return null;
                continue;
            }

            return attempt;
        }

        return null;
    }

    /// <summary>Runs one attempt as the continuation of the request that caused its run.</summary>
    /// <remarks>
    /// The runner has no request, so the run supplies both halves. Its correlation id goes on the
    /// log lines of the attempt and on every event the action writes, and its traceparent is the
    /// parent of the attempt's span, so the action's outbound calls carry that trace onward. Both
    /// last for the whole attempt, because events are stamped when the action saves.
    /// </remarks>
    private async Task<Outcome> ExecuteAsync(
        IDocumentStore store, WorkflowRun run, WorkflowActionAttempt attempt, bool undo, string tenantId, CancellationToken ct)
    {
        // A scratch tenant's attempt is marked for its own slug, so a request it makes is captured whichever flow started it.
        using var armed = barakoCMS.Infrastructure.Capture.ScratchRunMark.Arm(TenantScopes.SlugFor(tenantId));
        using var span = barakoCMS.Infrastructure.Tracing.BarakoTracing.StartWorkflowAction(
            run, attempt, TenantScopes.SlugFor(tenantId));
        using var correlation = barakoCMS.Infrastructure.Tracing.Correlation.BeginFrom(
            run.CorrelationId, barakoCMS.Infrastructure.Tracing.Correlation.TraceParentOf(span) ?? run.TraceParent);

        var outcome = await ExecuteAttemptAsync(run, attempt, undo, tenantId, ct);
        barakoCMS.Infrastructure.Tracing.BarakoTracing.RecordOutcome(span, outcome.Status);
        return outcome;
    }

    private async Task<Outcome> ExecuteAttemptAsync(
        WorkflowRun run, WorkflowActionAttempt attempt, bool undo, string tenantId, CancellationToken ct)
    {
        // A compensation is its own action with its own parameters and key, run against the same
        // entry and the same outputs.
        var actionType = undo ? attempt.Compensate?.Type ?? string.Empty : attempt.ActionType;
        var stored = undo ? attempt.Compensate?.Parameters ?? [] : attempt.Parameters;
        var idempotencyKey = undo ? attempt.Compensation!.IdempotencyKey : attempt.IdempotencyKey;
        var attemptsSoFar = undo ? attempt.Compensation!.Attempts - attempt.Compensation.Takeovers : attempt.Attempts - attempt.Takeovers;

        using var scope = services.CreateScopeForTenant(tenantId);
        await using var handlers = WorkflowActionSet.Build(scope.ServiceProvider, logger);
        var handler = handlers.Find(actionType);
        if (handler is null) return NoHandler(handlers, actionType);
        if (ConfigTestGate.SkipReason(scope.ServiceProvider, handler) is { } notRun) return NotRunInTest(notRun);

        if (await RefusedAsRunAsAsync(scope.ServiceProvider, run, ct) is { } refused)
        {
            return refused;
        }

        // Resolved from the scope, not a separately opened store.LightweightSession(tenantId), and
        // not disposed here: an IWorkflowAction is constructed from this same scope (the handler
        // lookup above already built one, for every registered action type that could be built) and receives this exact
        // instance through DI, since Marten registers IDocumentSession scoped and a scope caches the
        // first resolution. Content now carries real optimistic concurrency (#565 / D16), and a
        // handler that stores the triggering content back (UpdateFieldAction, when no TargetId is
        // given) does it through that DI session; loading content through a second, separate session
        // here meant the handler's Store() had no version Marten could vouch for and was refused
        // outright, which read from the outside as "the workflow never fired". One session for the
        // whole attempt is what keeps the load-then-store pattern every other write in this codebase
        // relies on.
        var content = await ContentForAsync(scope.ServiceProvider.GetRequiredService<IDocumentSession>(), run, undo, ct);
        if (content is null)
        {
            // Skipped rather than failed. The entry was deleted after the run was queued, so there
            // is nothing to send and nothing anybody can do about it: reporting it as a failure puts
            // a permanent red mark on a screen with no action behind it.
            return new Outcome(AttemptStatus.Skipped, "The content no longer exists.", 0);
        }

        var timer = Stopwatch.StartNew();

        // Held so a Publish action's messages are stored in the save that records the attempt, and
        // an attempt that fails or loses its lease leaves none behind.
        var staging = scope.ServiceProvider.GetService<Outbox.OutboxStaging>();
        if (staging is not null) staging.Holding = true;

        try
        {
            var variables = scope.ServiceProvider.GetRequiredService<ITemplateVariableExtractor>();
            ScheduledRunIdentity.Act(variables, run.RunAsUserId);
            var (parameters, credentialError) = barakoCMS.Features.Workflows.Actions.WebhookSigning.UnprotectCredentials(
                stored, scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Security.ISecretProtector>());

            if (credentialError is not null)
            {
                // Permanent: the key that would decrypt it is not coming back on a retry.
                timer.Stop();
                return new Outcome(AttemptStatus.Failed, credentialError, timer.ElapsedMilliseconds, Retryable: false);
            }

            var registry = scope.ServiceProvider.GetService<IWorkflowPluginRegistry>();
            var (masked, slots) = ActionOutputs.Mask(actionType, parameters, registry);
            var resolved = await ActionParameters.ResolveAsync(
                variables, actionType, masked, content, run.TriggerEvent, run.TriggeringEventSequence, ct, registry);

            var outputs = ActionOutputs.Kept(run);
            if (ActionOutputs.Substitute(actionType, resolved, slots, outputs) is { } missing)
            {
                // Retryable: with Continue, an earlier action can still be waiting on its own retry.
                timer.Stop();
                return new Outcome(AttemptStatus.Failed, missing, timer.ElapsedMilliseconds, Retryable: true);
            }

            Stamp(resolved, run, idempotencyKey, attemptsSoFar, undo ? attempt.Ordinal : null);

            var minted = await MintCallbackAsync(scope.ServiceProvider, run, attempt, undo, tenantId, resolved, ct);
            if (minted is { Handoff: null }) return NotSent(timer, minted);

            var result = await handler.RunAsync(ContextOf(run, attempt, undo, tenantId, resolved, content, outputs, minted?.Handoff), ct);
            timer.Stop();

            return OutcomeOf(result, undo, attempt, variables.Notes, staging, timer.ElapsedMilliseconds);
        }
        catch (Exception ex) when (UnknownOutcome(ex, ct) is { } unknown)
        {
            timer.Stop();
            return new Outcome(AttemptStatus.Unknown, unknown, timer.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            timer.Stop();
            return Crashed(ex, actionType, run, timer.ElapsedMilliseconds);
        }
    }

    /// <summary>
    /// For a step that waits for a callback and has not yet been called back, mints the address and commits
    /// its hash before the request goes out. Null for every other step, and for the second half of one that
    /// has been called back. A Publish step's id is derived from the secret key ring, since its message is
    /// sent later by the outbox, which has to derive the same id.
    /// </summary>
    private async Task<CallbackAttempts.Minted?> MintCallbackAsync(
        IServiceProvider scope, WorkflowRun run, WorkflowActionAttempt attempt, bool undo, string tenantId,
        Dictionary<string, string> resolved, CancellationToken ct)
    {
        if (undo || !CallbackAttempts.WantsCallback(attempt.ActionType, resolved) || CallbackAttempts.IsResumed(attempt))
        {
            return null;
        }

        KeyRing? ring = null;
        if (attempt.ActionType == "Publish")
        {
            ring = (scope.GetService<ISecretProtector>() as IKeyRingProtector)?.Ring;
            if (ring is null)
            {
                return CallbackAttempts.Minted.Refused("No key ring is configured to derive a callback address from.", retryable: false);
            }
        }

        return await CallbackAttempts.MintAsync(
            scope.GetRequiredService<IDocumentStore>(), config, tenantId, run.Id, attempt.Ordinal, _node, resolved, ct,
            allowPlainHttp: scope.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>()?.IsDevelopment() == true, ring: ring);
    }

    /// <summary>The failure of a step that refused to send, because its callback address could not be minted.</summary>
    private static Outcome NotSent(Stopwatch timer, CallbackAttempts.Minted minted)
    {
        timer.Stop();
        return new Outcome(AttemptStatus.Failed, minted.Refusal, timer.ElapsedMilliseconds, Retryable: minted.Retryable);
    }

    private static Outcome OutcomeOf(
        WorkflowActionResult result, bool undo, WorkflowActionAttempt attempt, IReadOnlyList<string> notes,
        Outbox.OutboxStaging? staging, long elapsedMs)
    {
        if (result.Parked)
        {
            // A Publish step parks with its message, which is stored in the save that stores the wait.
            var parked = ParkedOutcome(result.Wait!, undo, attempt, elapsedMs);
            if (parked is { Status: AttemptStatus.Parked, Wait.Poll: not null })
            {
                parked = parked with { ResponseStatus = result.ResponseStatus, PollNote = result.Note };
            }

            return parked.Status == AttemptStatus.Parked && staging is { Messages.Count: > 0 }
                ? parked with { Outbox = [.. staging.Messages] }
                : parked;
        }

        if (result.Succeeded)
        {
            var succeeded = Succeeded(result, undo ? null : attempt.Capture, notes, elapsedMs);
            return staging is { Messages.Count: > 0 } ? succeeded with { Outbox = [.. staging.Messages] } : succeeded;
        }

        return new Outcome(AttemptStatus.Failed, result.Error, elapsedMs, result.Retryable, ResponseStatus: result.ResponseStatus, Ended: result.Ended);
    }

    private static WorkflowContext ContextOf(
        WorkflowRun run, WorkflowActionAttempt attempt, bool undo, string tenantId, Dictionary<string, string> resolved,
        barakoCMS.Models.Content content, IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> outputs,
        CallbackHandoff? handoff = null) => new()
    {
        Parameters = resolved,
        Content = content,
        TriggerEvent = run.TriggerEvent, EventSequence = run.TriggeringEventSequence,
        TenantId = TenantScopes.SlugFor(tenantId),
        Outputs = outputs, ProducedFiles = ActionOutputs.KeptFiles(run), Ordinal = attempt.Ordinal, Undoing = undo,
        RunAs = run.RunAsUserId,
        RunStartedAt = run.CreatedAt,
        EarlierLinkWaits = undo ? [] : EarlierLinkWait.Of(run, attempt),
        Resumed = undo ? null : attempt.Wait?.ResumedBy,
        Wait = undo || attempt.Wait?.ResumedBy is null ? null : attempt.Wait,
        Callback = handoff,
    };

    /// <summary>
    /// The failure to record instead of running an attempt of a scheduled run whose user may no longer
    /// do what its steps do, or null when the run may go on. Asked of every attempt, undo included.
    /// </summary>
    /// <remarks>
    /// Permanent: the same user holds the same rights on a retry a moment later. The next scheduled
    /// run asks again, so a right given back lets that run go through. Nothing the steps would write
    /// has been written, since this comes before the action is built from its parameters.
    /// </remarks>
    private static async Task<Outcome?> RefusedAsRunAsAsync(IServiceProvider services, WorkflowRun run, CancellationToken ct)
    {
        // An imported run has no user to judge and must not read as nobody, which judges nothing. Refused for every attempt,
        // undo included, before the action is built.
        if (run.Imported) return new Outcome(AttemptStatus.Failed, ScheduledRunIdentity.ImportedRunRefusal, 0, Retryable: false);

        // The definition of a run carries no saver while it is imported and not yet saved here, and no saver reads as nobody. A run
        // queued before that could be read is refused too, so nothing runs as nobody on the strength of an archive.
        if (services.GetService<IDocumentSession>() is { } read
            && await read.LoadAsync<WorkflowDefinition>(run.WorkflowDefinitionId, ct) is { Imported: true })
        {
            return new Outcome(AttemptStatus.Failed, ScheduledRunIdentity.ImportedWorkflowRefusal, 0, Retryable: false);
        }

        if (run.RunAsUserId is not { } user) return null;

        return await ScheduledRunIdentity.RefusalAsync(services, run, user, ct) is { } reason
            ? new Outcome(AttemptStatus.Failed, reason, 0, Retryable: false)
            : null;
    }

    /// <summary>
    /// A step that asked to park the run, checked before anything of it is stored: only a first call of a
    /// step of the run may park, and what it names has to be something a signal can find and a deadline
    /// the runner can wake for.
    /// </summary>
    /// <remarks>
    /// Permanent when refused: the same step asks for the same thing on a retry. The wait is stored and
    /// served over the API, so the description is redacted and cut, and the kind and key are kept as
    /// given because signals match them exactly.
    /// </remarks>
    private static Outcome ParkedOutcome(WorkflowWait asked, bool undo, WorkflowActionAttempt attempt, long elapsedMs)
    {
        Outcome Refused(string reason) => new(AttemptStatus.Failed, reason, elapsedMs, Retryable: false);

        if (undo) return Refused("A step that undoes another cannot wait.");

        // The one step that may wait again is a poll that came due and found nothing final.
        var ticking = IsPollTick(attempt);
        if (attempt.Wait?.ResumedBy is not null && !ticking) return Refused("A step that was resumed cannot wait again.");

        if (string.IsNullOrWhiteSpace(asked.Kind) || string.IsNullOrWhiteSpace(asked.Key)
            || asked.Kind.Length > WorkflowWait.MaxTextLength || asked.Key.Length > WorkflowWait.MaxTextLength
            || asked.Expect?.Length > WorkflowWait.MaxTextLength)
        {
            return Refused($"A wait needs a kind and a key of at most {WorkflowWait.MaxTextLength} characters each.");
        }

        if (asked.Baseline?.Length > WorkflowWait.MaxTextLength)
        {
            return Refused($"A wait's baseline is at most {WorkflowWait.MaxTextLength} characters.");
        }

        var now = DateTimeOffset.UtcNow;
        if (ticking)
        {
            // A poll that ran past the deadline still parks: the deadline takes the step on its next claim.
            var before = attempt.Wait!;
            if (asked.Deadline != before.Deadline) return Refused("A poll cannot move the deadline of a wait.");
            if (asked.Kind != before.Kind || asked.Key != before.Key) return Refused("A poll cannot change what a wait watches.");
        }
        else if (asked.Deadline <= now || asked.Deadline > now + WorkflowWaitLimits.MaxTimeout + TimeSpan.FromMinutes(5))
        {
            return Refused($"A wait ends after now and within {WorkflowWaitLimits.MaxTimeout.TotalDays:0} days.");
        }

        var (poll, pollProblem) = PollOf(asked, ticking ? attempt.Wait : null, now);
        if (pollProblem is not null) return Refused(pollProblem);

        var description = barakoCMS.Core.CredentialRedaction.Redact(asked.Description ?? string.Empty) ?? string.Empty;
        if (description.Length > WorkflowWait.MaxDescriptionLength) description = description[..WorkflowWait.MaxDescriptionLength] + "...";

        return new Outcome(AttemptStatus.Parked, null, elapsedMs, Wait: new WorkflowWait
        {
            Kind = asked.Kind,
            Key = asked.Key,
            Expect = asked.Expect,
            Description = description,
            Deadline = asked.Deadline,
            Assignee = asked.Assignee,
            Nonce = asked.Nonce,
            Title = asked.Title,
            Baseline = asked.Baseline,
            Poll = poll,
        });
    }

    /// <summary>
    /// The poll state a park is stored with, or why it is refused. The runner keeps the count, the time of the last
    /// poll and the time of the next, and the step only says how the last poll went, so no trigger can poll more
    /// often than <see cref="WorkflowWaitLimits.MinPollInterval"/>, or more than <see cref="WorkflowWaitLimits.MaxPollsPerWait"/>
    /// times before the deadline. The next poll is one interval after the end of this call, and none when that is
    /// not before the deadline.
    /// </summary>
    /// <param name="asked">What the step asked to park on.</param>
    /// <param name="before">The wait the poll that is parking again came due on, or null for a first park.</param>
    private static (WorkflowWaitPoll? Poll, string? Problem) PollOf(WorkflowWait asked, WorkflowWait? before, DateTimeOffset now)
    {
        if (asked.Poll is not { } told)
        {
            return before is null ? (null, null) : (null, "A poll cannot end a wait that polls.");
        }

        var every = TimeSpan.FromSeconds(told.EverySeconds);
        if (before?.Poll is { } last)
        {
            if (told.EverySeconds != last.EverySeconds) return (null, "A poll cannot change how often a wait polls.");
        }
        else if (WorkflowWaitLimits.PollProblem(every, asked.Deadline - now) is { } problem)
        {
            return (null, problem);
        }

        var count = before?.Poll is { } counted ? counted.Count + 1 : 0;
        var next = now + every;

        return (new WorkflowWaitPoll
        {
            EverySeconds = told.EverySeconds,
            Count = count,
            LastAt = before is null ? null : now,
            LastOutcome = before is not null && Enum.IsDefined(told.LastOutcome ?? WorkflowPollOutcome.Waiting) ? told.LastOutcome : null,
            LastHttpStatus = before is not null && told.LastHttpStatus is >= 100 and <= 599 ? told.LastHttpStatus : null,
            Failures = before is null ? 0 : Math.Clamp(told.Failures, 0, WorkflowWaitLimits.MaxBadPollsInARow),
            NextAt = count < WorkflowWaitLimits.MaxPollsPerWait && next < asked.Deadline ? next : null,
        }, null);
    }

    /// <summary>The outcome of an action that threw.</summary>
    /// <remarks>
    /// A template over its size cap or too slow to read fails the same way on a retry, and its message
    /// names the limit and never a value, so it is recorded and not retried. For any other exception
    /// the message stays in the log only: a provider's error body can carry the credential that was
    /// sent, so only the exception type reaches the run record.
    /// </remarks>
    private Outcome Crashed(Exception ex, string actionType, WorkflowRun run, long elapsedMs)
    {
        logger.LogWarning(ex, "Workflow action {Type} failed in run {RunId}", actionType, run.Id);
        return ex is barakoCMS.Infrastructure.Services.TemplateRenderException or barakoCMS.Models.TemplateScanException
            ? new Outcome(AttemptStatus.Failed, ex.Message, elapsedMs, Retryable: false)
            : new Outcome(AttemptStatus.Failed, ex.GetType().Name, elapsedMs);
    }

    /// <summary>The error to record when an action ended with an unknown outcome, or null when it did not.</summary>
    /// <remarks>
    /// A timeout is not a failure, it is an unknown: the request may have arrived and the response
    /// been lost. Retrying it automatically is how a customer gets two invoices. A send that failed
    /// in a way that may be a message the provider took is the same, and says so itself.
    /// </remarks>
    private static string? UnknownOutcome(Exception ex, CancellationToken ct) => ex switch
    {
        SendOutcomeUnknownException sent => sent.Message,
        OperationCanceledException when ex is TaskCanceledException || !ct.IsCancellationRequested =>
            "The request timed out, so it is not known whether it arrived.",
        _ => null,
    };

    /// <summary>A success, with the outputs the workflow captured and why any were left out.</summary>
    /// <remarks>A compensation passes no capture and keeps nothing: no action after it reads it.</remarks>
    private static Outcome Succeeded(
        WorkflowActionResult result, IReadOnlyCollection<string>? capture, IEnumerable<string> templateNotes, long elapsedMs)
    {
        // Only what the workflow captured is kept. The rest of what the action returned is
        // dropped here, before anything is written.
        var (kept, dropped) = ActionOutputs.Keep(result.Outputs, capture);

        // What the templates left out on purpose, such as a loop stopped at its cap, is
        // recorded on the attempt so a message that is short of entries says why.
        var files = (result.ProducedFiles ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        var notes = templateNotes.Concat(string.IsNullOrWhiteSpace(result.Note) ? [] : [result.Note]).Concat(dropped is null ? [] : [dropped]).Concat(ActionOutputs.DroppedFilesNote(files.Count)).ToList();
        return new Outcome(
            AttemptStatus.Succeeded, notes.Count == 0 ? null : string.Join(" ", notes), elapsedMs, Outputs: kept,
            ResponseStatus: result.ResponseStatus,
            ProducedFiles: files.Count > 0 ? [.. files.Take(WorkflowActionResult.MaxProducedFiles)] : null,
            Created: result.Created?.ToList(), Ended: result.Ended);
    }

    /// <summary>A step a configuration test did not run, for an action that does not say it is safe in one.</summary>
    private static Outcome NotRunInTest(string reason) => new(AttemptStatus.Skipped, reason, 0, SkippedInTest: true);

    private static Outcome NoHandler(WorkflowActionSet handlers, string actionType) =>
        handlers.NotBuiltError(actionType) is { } notBuilt
            // Retryable, so the normal attempt limit ends it: the action that could not be built may
            // be this one, and a constructor that failed on a setting can succeed once it is fixed.
            ? new Outcome(AttemptStatus.Failed, notBuilt, 0, Retryable: true, Registered: false)
            // Permanent: no amount of waiting registers a handler that the host was not built with.
            : new Outcome(AttemptStatus.Failed, $"No handler is registered for action type '{actionType}'.", 0, Retryable: false, Registered: false);

    private static async Task<barakoCMS.Models.Content?> ContentForAsync(
        IDocumentSession session, WorkflowRun run, bool undo, CancellationToken ct)
    {
        // An erased entry cannot be loaded, and a Deleted action is told only which entry went.
        if (run.TriggerEvent == WorkflowEvents.Schedule && run.ScheduledFor is { } at)
        {
            return new ScheduledContent(run.ContentType, at, run.ScheduledPreviousFor);
        }

        var content = run.TriggerEvent == WorkflowEvents.Deleted
            ? new ErasedContent(run.ContentId, run.ContentType)
            : await session.LoadAsync<barakoCMS.Models.Content>(run.ContentId, ct);

        // An undo is still owed when the entry has gone since: what it undoes went out to a third
        // party, and the outputs it reads name that, not the entry.
        return undo ? content ?? new ErasedContent(run.ContentId, run.ContentType) : content;
    }

    private static void Stamp(
        Dictionary<string, string> resolved, WorkflowRun run, string idempotencyKey, int attemptsSoFar, int? compensationOf)
    {
        resolved["IdempotencyKey"] = idempotencyKey;

        // What the delivery log needs to say which run a delivery belonged to. Same channel as
        // the idempotency key, because the parameters are the only thing an action receives.
        resolved["RunId"] = run.Id.ToString();
        resolved["WorkflowId"] = run.WorkflowDefinitionId.ToString();
        resolved["TriggerEvent"] = run.TriggerEvent;
        resolved["Attempt"] = (attemptsSoFar + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Tells an action it is undoing the action at this position rather than doing its own
        // work, for one type that serves as both.
        if (compensationOf is { } ordinal)
        {
            resolved["CompensationOf"] = ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private void Apply(WorkflowActionAttempt attempt, Outcome outcome)
    {
        var finishedAt = DateTimeOffset.UtcNow;

        if (outcome.Status == AttemptStatus.Parked && IsPollTick(attempt) && outcome.Wait?.Poll is not null)
        {
            ApplyPollTick(attempt, outcome, finishedAt);
            return;
        }

        attempt.Attempts++;
        attempt.LeasedBy = null;
        attempt.LeaseExpiresAt = null;
        attempt.DurationMs = outcome.ElapsedMs;
        attempt.ResponseStatus = outcome.ResponseStatus;
        attempt.Error = Clean(outcome.Error);

        // From the attempt as stored now, which a reload after a refused save has already merged
        // with the other writer's entries. The entry is appended here and nowhere else.
        attempt.RecordAttempt(new WorkflowAttemptEntry
        {
            Number = attempt.Attempts,
            StartedAt = finishedAt.AddMilliseconds(-outcome.ElapsedMs),
            FinishedAt = finishedAt,
            Outcome = outcome.Status,
            ResponseStatus = outcome.ResponseStatus,
            Error = attempt.Error,
            Retryable = outcome.Status == AttemptStatus.Failed ? outcome.Retryable : null,
            DurationMs = outcome.ElapsedMs,
        });

        if (outcome.Status == AttemptStatus.Parked && CallbackAttempts.ResumedBeforeParking(attempt, outcome.Wait!))
        {
            // The callback came in while the request was still being recorded. The wait is over, so the
            // step is called again for its second half and the run does not park.
            attempt.Status = AttemptStatus.Pending;
            attempt.Retryable = null;
            attempt.NextAttemptAt = null;
            attempt.CompletedAt = null;
            return;
        }

        if (outcome.Status == AttemptStatus.Parked)
        {
            // The wait began when the step started, so a signal that came in while the step was
            // deciding to wait is not read as older than it.
            outcome.Wait!.ParkedAt = finishedAt.AddMilliseconds(-outcome.ElapsedMs);
            attempt.Status = AttemptStatus.Parked;
            attempt.Wait = outcome.Wait;
            attempt.Retryable = null;
            attempt.NextAttemptAt = null;
            attempt.CompletedAt = null;
            return;
        }

        CallbackAttempts.Settle(attempt, outcome.Status);

        if (outcome.Status == AttemptStatus.Failed
            && outcome.Retryable
            && attempt.Attempts < WorkflowRetryPolicy.MaxAttempts)
        {
            attempt.Status = AttemptStatus.Pending;
            attempt.Retryable = null;
            attempt.NextAttemptAt = DateTimeOffset.UtcNow.Add(WorkflowRetryPolicy.Backoff(attempt.Attempts, Random.Shared));
            return;
        }

        ApplyEnded(attempt, outcome);
    }

    /// <summary>The attempt as it stands once its step ended: succeeded, failed for good, skipped or unknown. A step that ended keeps the wait it ended with.</summary>
    private static void ApplyEnded(WorkflowActionAttempt attempt, Outcome outcome)
    {
        attempt.Status = outcome.Status;
        attempt.SkippedInTest = outcome.SkippedInTest;
        attempt.Outputs = outcome.Status == AttemptStatus.Succeeded ? outcome.Outputs : null;
        attempt.ProducedFiles = outcome.Status == AttemptStatus.Succeeded ? outcome.ProducedFiles : null;
        attempt.Created = outcome.Status == AttemptStatus.Succeeded ? outcome.Created : null;
        attempt.Wait = outcome is { Status: AttemptStatus.Succeeded or AttemptStatus.Failed, Ended: { } ended } ? ended : attempt.Wait;
        attempt.Retryable = outcome.Status == AttemptStatus.Failed ? outcome.Retryable : null;
        attempt.NextAttemptAt = null;
        attempt.CompletedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// A poll that came due and parked again. It is not an attempt: counted as one, five ticks would use up the tries a
    /// real failure needs. It leaves no entry in the history either, since a wait of 500 polls would push the park out of
    /// it. How the last poll went is kept in the wait's poll state, and the attempt's error holds a bad one.
    /// </summary>
    private static void ApplyPollTick(WorkflowActionAttempt attempt, Outcome outcome, DateTimeOffset finishedAt)
    {
        attempt.LeasedBy = null;
        attempt.LeaseExpiresAt = null;
        attempt.DurationMs = outcome.ElapsedMs;
        attempt.ResponseStatus = outcome.ResponseStatus;
        attempt.Error = Clean(outcome.PollNote);

        outcome.Wait!.ParkedAt = attempt.Wait!.ParkedAt;
        attempt.Status = AttemptStatus.Parked;
        attempt.Wait = outcome.Wait;
        attempt.Retryable = null;
        attempt.NextAttemptAt = null;
        attempt.CompletedAt = null;
    }

    private static void ApplyUndo(CompensationState undo, Outcome outcome)
    {
        undo.Attempts++;
        undo.LeasedBy = null;
        undo.LeaseExpiresAt = null;
        undo.DurationMs = outcome.ElapsedMs;
        undo.Error = Clean(outcome.Error);

        // A compensation the gate did not run in a test did not fail. It is not retried, and the action it would
        // undo stays done, so the run reads Incomplete.
        if (outcome.SkippedInTest)
        {
            undo.Error = Clean("Not run in a configuration test. " + outcome.Error);
            undo.Status = CompensationStatus.NotDeclared;
            undo.SkippedInTest = true;
            undo.NextAttemptAt = null;
            undo.CompletedAt = DateTimeOffset.UtcNow;
            return;
        }

        if (outcome.Status == AttemptStatus.Failed
            && outcome.Retryable
            && undo.Attempts < WorkflowRetryPolicy.MaxAttempts)
        {
            undo.Status = CompensationStatus.Pending;
            undo.NextAttemptAt = DateTimeOffset.UtcNow.Add(WorkflowRetryPolicy.Backoff(undo.Attempts, Random.Shared));
            return;
        }

        undo.Status = outcome.Status switch
        {
            AttemptStatus.Succeeded => CompensationStatus.Succeeded,
            AttemptStatus.Unknown => CompensationStatus.Unknown,
            _ => CompensationStatus.Failed,
        };
        undo.NextAttemptAt = null;
        undo.CompletedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// An error as it is stored: credentials removed first, so a cut cannot leave half of one. Every rule applies,
    /// a GUID-shaped value included, since a key can look like one.
    /// </summary>
    private static string? Clean(string? error) =>
        error is null ? null : Truncate(barakoCMS.Core.CredentialRedaction.Redact(error) ?? string.Empty);

    private static string Truncate(string value) =>
        value.Length <= 500 ? value : value[..500] + "...";

    /// <summary>How one attempt went, before it is written onto the run.</summary>
    /// <param name="Status">The attempt's status, before a retryable failure is queued again.</param>
    /// <param name="Error">Why it failed, or a note on a success. Never a response body.</param>
    /// <param name="ElapsedMs">How long the action took.</param>
    /// <param name="Retryable">For a failure, whether trying again could change the answer.</param>
    /// <param name="Outputs">On a success, the outputs the workflow captures, already filtered.</param>
    /// <param name="ProducedFiles">On a success, the stored files the action declared it made on this run.</param>
    /// <param name="ResponseStatus">The status the action's remote call answered with, when it reported one.</param>
    /// <param name="Outbox">On a success or a park, the messages the action queued, stored in the save that records the outcome.</param>
    /// <param name="Created">On a success, the entries the action reported it created.</param>
    /// <param name="Registered">Whether a handler was found for the action type. Only then is the type used as a metric label.</param>
    /// <param name="Wait">For a Parked status, what the step waits for.</param>
    /// <param name="SkippedInTest">For a Skipped status, whether a configuration test did not run the step.</param>
    /// <param name="Ended">For a Succeeded status of a core Wait step, the wait the attempt keeps from then on.</param>
    /// <param name="PollNote">For a poll that parked again, what was wrong with the poll, when it was a bad one.</param>
    private readonly record struct Outcome(
        AttemptStatus Status, string? Error, long ElapsedMs, bool Retryable = true, bool Registered = true,
        Dictionary<string, string>? Outputs = null, int? ResponseStatus = null, IReadOnlyList<OutboxMessage>? Outbox = null,
        List<Guid>? ProducedFiles = null, List<barakoCMS.Models.CreatedRef>? Created = null, WorkflowWait? Wait = null,
        bool SkippedInTest = false, WorkflowWait? Ended = null, string? PollNote = null);
}
