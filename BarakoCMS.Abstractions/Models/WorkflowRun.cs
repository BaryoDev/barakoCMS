using System.Text.Json.Serialization;

namespace barakoCMS.Models;

/// <summary>
/// One firing of a workflow: what was decided, what has been attempted, and how each went.
/// </summary>
/// <remarks>
/// This is a work queue as much as a record. The projection writes it and returns; a background
/// runner picks the attempts up and executes them.
///
/// The split exists because <c>WorkflowProjection</c> runs inside Marten's async daemon, which
/// processes a shard sequentially. An action that posts to Facebook, then emails a list, then
/// tweets holds that shard for three third-party calls: a slow provider stalls workflow processing
/// for every tenant, and a hanging one stops it. That is also why each action's outcome is
/// recorded on the run.
///
/// It is the outbox pattern, and the event stream was already half of it.
/// </remarks>
public class WorkflowRun
{
    public Guid Id { get; set; }

    /// <summary>
    /// When this run was last written, stamped by the store on every save. The default value on a
    /// run stored before this was kept.
    /// </summary>
    /// <remarks>
    /// Whole milliseconds, so a cursor built from it compares equal to the stored value. A client
    /// asking what changed reads this, ordered with <see cref="Id"/> as the tiebreak. A deletion
    /// does not touch it, so deletions are not visible through it.
    /// </remarks>
    public DateTimeOffset UpdatedAt { get; set; }

    public Guid WorkflowDefinitionId { get; set; }

    /// <summary>The workflow's name when it fired, so a run stays readable after a rename.</summary>
    public string WorkflowName { get; set; } = string.Empty;

    public Guid ContentId { get; set; }

    /// <summary>
    /// For a run a schedule started, the due time it is for (UTC). Null for every other run. Such
    /// a run has no entry: <see cref="ContentId"/> is empty.
    /// </summary>
    public DateTime? ScheduledFor { get; set; }

    /// <summary>For a scheduled run, the due time before <see cref="ScheduledFor"/>. Null when there was none.</summary>
    public DateTime? ScheduledPreviousFor { get; set; }

    public string ContentType { get; set; } = string.Empty;

    public string TriggerEvent { get; set; } = string.Empty;

    /// <summary>
    /// The user who started the run by hand. Null for a run an event started, and on a run stored
    /// before this was kept.
    /// </summary>
    public Guid? StartedBy { get; set; }

    /// <summary>
    /// The user a run on the Schedule trigger acts as: the workflow's last saver when the run was
    /// queued. Null for every other run, and for a scheduled run of a definition with no saver.
    /// </summary>
    /// <remarks>
    /// Copied with the actions, so a run is judged as the user who vouched for the steps it carries
    /// even if the workflow is saved by somebody else before it runs. It names the user and carries
    /// no rights: each attempt is judged against the rights the user holds then.
    /// </remarks>
    public Guid? RunAsUserId { get; set; }

    /// <summary>
    /// True for a run a tenant import wrote from an archive. Such a run is a record of what happened elsewhere and is never
    /// attempted again here: a null <see cref="RunAsUserId"/> reads as nobody, which judges no rights, so the identity the
    /// run had cannot be dropped and the run still go on. Stored additively: a run written before this existed reads false.
    /// </summary>
    public bool Imported { get; set; }

    /// <summary>
    /// The content types the workflow fired on when the run was queued, for a run that acts as a user.
    /// Null for every other run. The judge asked at each attempt reads these and not the stored
    /// definition, so a workflow that triggers on several types is judged for all of them and an edit
    /// made after queueing changes nothing.
    /// </summary>
    public List<string>? RunAsContentTypes { get; set; }

    /// <summary>What runs this run, copied from the workflow when it was queued. Null for the built-in runner.</summary>
    public string? Executor { get; set; }

    /// <summary>
    /// The key a module fired the trigger with, or null. A second fire with the same key for the same
    /// entry and workflow queues no run.
    /// </summary>
    public string? TriggerKey { get; set; }

    /// <summary>
    /// The sequence of the event that caused this run.
    /// </summary>
    /// <remarks>
    /// Carried so a retry can tell whether it has been overtaken. A run for revision 4 that is
    /// retried after revision 7 was published posts stale content, and the operator pressing retry
    /// has no way to know that from the error message alone.
    /// </remarks>
    public long TriggeringEventSequence { get; set; }

    /// <summary>
    /// The correlation id of the request that caused this run: the one on the event that triggered
    /// it, which is the one the request answered with in <c>X-Correlation-ID</c>.
    /// </summary>
    /// <remarks>
    /// Null when no request caused it, such as a scheduled publish, and on a run stored before this
    /// was kept. Events an action of this run writes carry the same id, so the chain from a request
    /// to everything it set off shares one value.
    /// </remarks>
    public string? CorrelationId { get; set; }

    /// <summary>
    /// The W3C <c>traceparent</c> of the span that wrote the triggering event, which the runner
    /// starts each action's span under. Null when there was none.
    /// </summary>
    public string? TraceParent { get; set; }

    public RunStatus Status { get; set; } = RunStatus.Pending;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>
    /// The earliest moment the runner could claim an attempt of this run. <see cref="DueAtOnce"/>
    /// when one can be claimed now. Null once nothing is left to claim, and on a run stored before
    /// this was kept.
    /// </summary>
    /// <remarks>
    /// On the run rather than only on its attempts so the runner can ask the database for due runs.
    /// Filtering after the read meant twenty backing-off runs hid every run queued behind them. The
    /// runner reads a null on an unfinished run as due, so a run stored without it is still claimed.
    /// </remarks>
    public DateTimeOffset? NextDueAt { get; set; }

    /// <summary>When this run was told to stop. Null for a run nobody stopped.</summary>
    /// <remarks>
    /// Kept apart from the status because a cancel leaves an attempt that is running under a live
    /// lease alone: the request is already with the third party. The run stays Running until that
    /// attempt records its outcome, and this is what tells the runner to start nothing after it and
    /// not to queue it again if it failed.
    /// </remarks>
    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>
    /// The <see cref="WorkflowWait.Key"/> of the open wait of a parked attempt, or null when no
    /// attempt of the run is parked. Recomputed with the attempts.
    /// </summary>
    /// <remarks>
    /// Indexed, so a signal finds the runs parked on a key without reading the others. It is the key
    /// alone: the kind is checked on the runs it returns.
    /// </remarks>
    public string? ParkedKey { get; set; }

    /// <summary>
    /// The <see cref="WorkflowWait.Key"/> of the last callback wait of the run that a callback or the
    /// deadline has ended, or null. It is how a repeat of a callback that already resumed the run is
    /// found and answered. Recomputed with the attempts, and removed with the run.
    /// </summary>
    /// <remarks>
    /// Indexed on its own, apart from <see cref="ParkedKey"/>: that index is meant for the runs that
    /// are waiting now. The key is the hash of the address, never the address. A run with two callback
    /// steps answers a repeat of the first one's address as unknown once the second has ended.
    /// </remarks>
    public string? UsedCallbackKey { get; set; }

    /// <summary>
    /// True while an attempt of the run is parked on a wait that polls, so the polling runs of a tenant are
    /// counted from the parked runs alone. Recomputed with the attempts. False for a run stored before this
    /// was kept, which cannot hold a polling wait.
    /// </summary>
    public bool ParkedPolling { get; set; }

    /// <summary>What <see cref="NextDueAt"/> holds for a run with an attempt that has no wait.</summary>
    /// <remarks>
    /// A fixed moment in the past, not the writing node's clock. The reader compares with its own
    /// clock, so a time taken from a node that runs ahead would make every other node wait out the
    /// difference before claiming a run that is due.
    /// </remarks>
    public static readonly DateTimeOffset DueAtOnce = DateTimeOffset.UnixEpoch;

    /// <summary>When an operator abandoned the run. Null for a run nobody abandoned.</summary>
    public DateTimeOffset? AbandonedAt { get; set; }

    /// <summary>When the run started undoing the actions that succeeded. Null for a run that never did.</summary>
    public DateTimeOffset? CompensationStartedAt { get; set; }

    /// <summary>Where the undoing stands. Null for a run that was never rolled back.</summary>
    public RunCompensation? Compensation { get; set; }

    public List<WorkflowActionAttempt> Actions { get; set; } = new();

    /// <summary>
    /// A baseline is a hash of entry data and is kept only while its step can still read it: parked, or
    /// resumed and waiting to be called again. Once the step has ended, any way it ended, it goes.
    /// </summary>
    private void ClearEndedBaselines()
    {
        foreach (var attempt in Actions)
        {
            if (attempt.Wait is { Baseline: not null } wait
                && attempt.Status is not (AttemptStatus.Parked or AttemptStatus.Pending or AttemptStatus.Running))
            {
                wait.Baseline = null;
            }
        }
    }

    /// <summary>Recomputes <see cref="Status"/> and <see cref="NextDueAt"/> from the attempts.</summary>
    /// <remarks>
    /// PartiallyFailed is a real state rather than a rounding of Failed. "Post to Facebook, then
    /// email, then tweet" is three independent things, and reporting the whole run as failed because
    /// the mail server was down hides that two of them went out, which is exactly what an operator
    /// deciding whether to retry needs to know.
    ///
    /// A stopped run reads Cancelled once nothing of it is waiting or in flight, whatever its
    /// actions did, an Unknown one included. The attempts say which of them went out.
    ///
    /// A run with a parked step reads Parked and is not finished: it holds no lease, and its
    /// <see cref="NextDueAt"/> is the step's deadline, or its next poll when that comes first.
    /// </remarks>
    public void Recompute()
    {
        ClearEndedBaselines();
        NextDueAt = EarliestClaim();
        ParkedKey = Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait?.Key ?? OpenCallbackKey();
        UsedCallbackKey = UsedCallbackKeyOf();
        ParkedPolling = Actions.Any(a => a.Status == AttemptStatus.Parked && a.Wait?.Poll is not null);

        var undoing = Actions.Any(a => a.Compensation?.Status is CompensationStatus.Pending or CompensationStatus.Running);
        Compensation = CompensationStartedAt is null ? null
            : undoing ? RunCompensation.Compensating
            : Actions.All(a => a.Compensation is null || a.Compensation.Status == CompensationStatus.Succeeded)
                ? RunCompensation.Compensated
                : RunCompensation.Incomplete;

        if (Actions.Count == 0)
        {
            Status = RunStatus.Succeeded;
            CompletedAt ??= DateTimeOffset.UtcNow;
            return;
        }

        // Parked when nothing ahead of the parked step is still to run: its deadline is the run's next
        // due time, and the steps after it wait behind it. Anything ahead of it, such as a step
        // waiting on a retry, keeps the run reading as it did.
        if (!undoing && Actions.Where(a => a.Status == AttemptStatus.Parked).OrderBy(a => a.Ordinal).FirstOrDefault() is { } parked
            && !Actions.Any(a => a.Ordinal < parked.Ordinal && (a.Status is AttemptStatus.Pending or AttemptStatus.Running)))
        {
            Status = RunStatus.Parked;
            return;
        }

        // A run that is undoing what it did is still at work, so it reads Running and stays due.
        if (undoing || Actions.Any(a => a.Status is AttemptStatus.Pending or AttemptStatus.Running))
        {
            Status = undoing || Actions.Any(a => a.Status != AttemptStatus.Pending) ? RunStatus.Running : RunStatus.Pending;
            return;
        }

        if (CancelledAt is not null || Actions.Any(a => a.Status == AttemptStatus.Cancelled))
        {
            Status = RunStatus.Cancelled;
            CompletedAt ??= DateTimeOffset.UtcNow;
            return;
        }

        // An action skipped because the one before it failed did not go well, so it does not count
        // towards a run that succeeded. Skipped because the content went still does.
        var succeeded = Actions.Count(a =>
            a.Status == AttemptStatus.Succeeded || (a.Status == AttemptStatus.Skipped && a.HaltedBy is null));

        Status = succeeded == Actions.Count
            ? RunStatus.Succeeded
            : succeeded == 0 ? RunStatus.Failed : RunStatus.PartiallyFailed;

        CompletedAt ??= DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Stops the run: every attempt that has not started becomes Cancelled, and the run is marked so
    /// nothing more is started.
    /// </summary>
    /// <remarks>
    /// An attempt running under a live lease is left. Its request is already with the third party
    /// and changing the record would not recall it.
    ///
    /// An attempt still marked Running after its lease ran out is one the runner would start again,
    /// so it is stopped too, but as Unknown and not as Cancelled. It was claimed, so its request may
    /// have gone out, and Cancelled is kept for an action that never did.
    ///
    /// A parked step holds no lease and has sent nothing, so it is Cancelled, and its wait ends with it.
    ///
    /// A run with nothing waiting and nothing in flight has finished, and is left exactly as it is.
    /// Marking it would rewrite what a run that succeeded or failed says happened.
    /// </remarks>
    /// <returns>How many attempts were stopped, Cancelled and Unknown together.</returns>
    public int Cancel(DateTimeOffset now)
    {
        if (!Actions.Any(a => a.Status is AttemptStatus.Pending or AttemptStatus.Running or AttemptStatus.Parked
                || a.Compensation?.Status is CompensationStatus.Pending or CompensationStatus.Running))
        {
            return 0;
        }

        CancelledAt ??= now;

        var stopped = StopCompensations(now);

        foreach (var attempt in Actions)
        {
            var abandoned = attempt.Status == AttemptStatus.Running && !(attempt.LeaseExpiresAt > now);
            if (attempt.Status is not (AttemptStatus.Pending or AttemptStatus.Parked) && !abandoned) continue;

            if (abandoned)
            {
                attempt.Status = AttemptStatus.Unknown;
                attempt.Error = InFlightWhenStopped;
            }
            else
            {
                attempt.Status = AttemptStatus.Cancelled;
            }

            attempt.NextAttemptAt = null;
            attempt.LeasedBy = null;
            attempt.LeaseExpiresAt = null;
            attempt.CompletedAt = now;
            stopped++;
        }

        Recompute();
        return stopped;
    }

    /// <summary>
    /// Stops every compensation that has not finished: Cancelled when it never started, Unknown when
    /// it was claimed and its lease ran out, and left alone while a live lease holds it.
    /// </summary>
    private int StopCompensations(DateTimeOffset now)
    {
        var stopped = 0;

        foreach (var undo in Actions.Select(a => a.Compensation).OfType<CompensationState>())
        {
            var abandoned = undo.Status == CompensationStatus.Running && !(undo.LeaseExpiresAt > now);
            if (undo.Status != CompensationStatus.Pending && !abandoned)
            {
                continue;
            }

            undo.Status = abandoned ? CompensationStatus.Unknown : CompensationStatus.Cancelled;
            if (abandoned)
            {
                undo.Error = InFlightWhenStopped;
            }
            undo.NextAttemptAt = null;
            undo.LeasedBy = null;
            undo.LeaseExpiresAt = null;
            undo.CompletedAt = now;
            stopped++;
        }

        return stopped;
    }

    /// <summary>Whether any action of this run declares a compensation.</summary>
    internal bool DeclaresCompensation => Actions.Any(a => a.Compensate is not null);

    /// <summary>
    /// Starts undoing the run: what has not started forward is cancelled, and every action that
    /// succeeded gets its compensation queued, or is marked as having none.
    /// </summary>
    /// <remarks>
    /// The compensations run one at a time, the highest ordinal first, and the runner claims them
    /// once nothing forward is left. A run that already started is left as it is. Internal with
    /// <see cref="HaltAfter"/>: the runner and the abandon endpoint are the only callers.
    /// </remarks>
    /// <returns>How many compensations were queued.</returns>
    internal int StartCompensation(DateTimeOffset now)
    {
        if (CompensationStartedAt is not null)
        {
            return 0;
        }

        CompensationStartedAt = now;
        CompletedAt = null;

        var queued = 0;

        foreach (var attempt in Actions)
        {
            if (attempt.Status is AttemptStatus.Pending or AttemptStatus.Parked)
            {
                attempt.Status = AttemptStatus.Cancelled;
                attempt.NextAttemptAt = null;
                attempt.CompletedAt = now;
                continue;
            }

            if (attempt.Status != AttemptStatus.Succeeded)
            {
                continue;
            }

            if (attempt.Compensate is null)
            {
                attempt.Compensation = new CompensationState { Status = CompensationStatus.NotDeclared, CompletedAt = now };
                continue;
            }

            attempt.Compensation = new CompensationState
            {
                Status = CompensationStatus.Pending,
                IdempotencyKey = $"{attempt.IdempotencyKey}-undo",
            };
            queued++;
        }

        return queued;
    }

    /// <summary>The compensation the runner should claim next, or null.</summary>
    /// <remarks>
    /// Null while anything forward is waiting or in flight, while a compensation is held under a
    /// live lease, and while the next one in reverse order waits on its retry: the last action is
    /// undone before the one before it is touched.
    /// </remarks>
    internal WorkflowActionAttempt? NextCompensation(DateTimeOffset now)
    {
        if (Actions.Any(a => a.Status is AttemptStatus.Pending or AttemptStatus.Running or AttemptStatus.Parked))
        {
            return null;
        }

        foreach (var attempt in Actions.OrderByDescending(a => a.Ordinal))
        {
            var undo = attempt.Compensation;
            if (undo?.Status is not (CompensationStatus.Pending or CompensationStatus.Running))
            {
                continue;
            }

            if (undo.Status == CompensationStatus.Running)
            {
                return undo.LeaseExpiresAt > now ? null : attempt;
            }

            return undo.NextAttemptAt is { } due && due > now ? null : attempt;
        }

        return null;
    }

    /// <summary>
    /// Skips what is left after an attempt that ended Failed or Unknown, when that attempt is set to
    /// <see cref="WorkflowFailurePolicy.Halt"/>.
    /// </summary>
    /// <remarks>
    /// Skipped and not left Pending. A Pending attempt reads as work the runner will get to, and
    /// the run would stay unfinished with nothing in it that can be claimed.
    ///
    /// Does nothing for an attempt that is still waiting on a retry, that succeeded, that was
    /// skipped because the content went, or that is set to continue. Attempts before it, and
    /// attempts after it that already finished, are left as they are. The caller recomputes.
    ///
    /// Internal with <see cref="ResumeAfter"/>: the runner and the retry endpoint are the only
    /// callers, and a host has no reason to move a run's attempts itself.
    /// </remarks>
    /// <returns>How many attempts were skipped.</returns>
    internal int HaltAfter(WorkflowActionAttempt failed, DateTimeOffset now)
    {
        if (failed.OnFailure != WorkflowFailurePolicy.Halt) return 0;
        if (failed.Status is not (AttemptStatus.Failed or AttemptStatus.Unknown)) return 0;

        var skipped = 0;

        foreach (var attempt in Actions)
        {
            if (attempt.Ordinal <= failed.Ordinal || attempt.Status != AttemptStatus.Pending) continue;

            attempt.Status = AttemptStatus.Skipped;
            attempt.HaltedBy = failed.Ordinal;
            attempt.Error = SkippedAfterHalt;
            attempt.NextAttemptAt = null;
            attempt.CompletedAt = now;
            skipped++;
        }

        return skipped;
    }

    /// <summary>
    /// Queues again every attempt that was skipped because the attempt at this ordinal failed.
    /// </summary>
    /// <remarks>
    /// The other half of <see cref="HaltAfter"/>, for when the failed attempt is retried. Only the
    /// attempts that one skipped: an attempt skipped because the content went stays skipped. The
    /// caller recomputes.
    /// </remarks>
    /// <returns>How many attempts were queued again.</returns>
    internal int ResumeAfter(int ordinal)
    {
        var resumed = 0;

        foreach (var attempt in Actions)
        {
            if (attempt.Status != AttemptStatus.Skipped || attempt.HaltedBy != ordinal) continue;

            attempt.Status = AttemptStatus.Pending;
            attempt.HaltedBy = null;
            attempt.Error = null;
            attempt.NextAttemptAt = null;
            attempt.CompletedAt = null;
            resumed++;
        }

        return resumed;
    }

    /// <summary>
    /// Ends the wait of a parked attempt: it goes back to Pending for the runner to call again, with
    /// the wait recording what resumed it and when.
    /// </summary>
    /// <remarks>
    /// The caller saves the run, and the save is the claim. Two resumers, a condition and a deadline or
    /// two nodes, both load the run with the attempt parked and both call this. Their writes carry the
    /// same version, so the second is refused by optimistic concurrency and loads the run again, where
    /// the attempt is no longer parked and this returns false. Internal with <see cref="HaltAfter"/>:
    /// the runner and the signal service are the only callers.
    /// </remarks>
    /// <returns>True when this call resumed the attempt. False when it was not parked, or was resumed already.</returns>
    internal bool Resume(WorkflowActionAttempt attempt, WorkflowResume reason, DateTimeOffset now)
    {
        if (attempt.Wait is not { ResumedBy: null } wait || !CanBeResumed(attempt, wait)) return false;

        wait.ResumedBy = reason;
        wait.ResumedAt = now;

        // A met wait is finished with what it compared against: the step does not ask again. A timeout
        // keeps it, because the step asks the trigger once more before it takes the timeout.
        if (reason == WorkflowResume.ConditionMet)
        {
            wait.Baseline = null;
        }

        // A callback can arrive while the step that sent the request is still recording that it did.
        // That attempt is still Running and stays so: the runner, finding the wait already resumed
        // when it records the send, puts the attempt back to Pending instead of parking it.
        if (attempt.Status == AttemptStatus.Parked)
        {
            attempt.Status = AttemptStatus.Pending;
            attempt.NextAttemptAt = null;
        }

        Recompute();
        return true;
    }

    private static bool CanBeResumed(WorkflowActionAttempt attempt, WorkflowWait wait) =>
        attempt.Status == AttemptStatus.Parked
        || (attempt.Status == AttemptStatus.Running && wait.Kind == WorkflowWait.CallbackKind);

    /// <summary>
    /// The key of a callback wait that is open on an attempt that is still sending: the callback may come
    /// before the send is recorded, and finds the run by this key. Null once a callback has ended it.
    /// </summary>
    private string? OpenCallbackKey() =>
        Actions.Where(a => a.Status == AttemptStatus.Running)
            .Select(a => a.Wait)
            .FirstOrDefault(w => w is { Kind: WorkflowWait.CallbackKind, ResumedBy: null } && !string.IsNullOrEmpty(w.Key))?.Key;

    /// <summary>The key of the last callback wait that has been ended, for the answer to a repeat.</summary>
    private string? UsedCallbackKeyOf() =>
        Actions.OrderByDescending(a => a.Ordinal)
            .Select(a => a.Wait)
            .FirstOrDefault(w => w is { Kind: WorkflowWait.CallbackKind, ResumedBy: not null } && !string.IsNullOrEmpty(w.Key))?.Key;

    /// <summary>The error on an attempt skipped because an earlier one set to halt failed.</summary>
    internal const string SkippedAfterHalt =
        "Not run: an earlier action failed and is set to halt the run. Retry that action to run this one.";

    /// <summary>The error on an attempt that was claimed, never reported back, and was then stopped.</summary>
    public const string InFlightWhenStopped =
        "The action was in flight when the run was stopped and never reported back, so it is not known whether it arrived.";

    /// <summary>
    /// Mirrors the order the runner claims in: a waiting attempt does not hold up the ones after it
    /// unless it is set to halt, and nothing past a running attempt is looked at until that one
    /// finishes or its lease runs out.
    /// </summary>
    private DateTimeOffset? EarliestClaim()
    {
        DateTimeOffset? earliest = null;

        if (!Actions.Any(a => a.Status is AttemptStatus.Pending or AttemptStatus.Running or AttemptStatus.Parked))
        {
            var undo = Actions.OrderByDescending(a => a.Ordinal).Select(a => a.Compensation)
                .FirstOrDefault(c => c?.Status is CompensationStatus.Pending or CompensationStatus.Running);

            return undo is null ? null
                : undo.Status == CompensationStatus.Running ? undo.LeaseExpiresAt ?? DueAtOnce
                : undo.NextAttemptAt ?? DueAtOnce;
        }

        foreach (var attempt in Actions.OrderBy(a => a.Ordinal))
        {
            if (attempt.Status == AttemptStatus.Running)
            {
                return Earlier(earliest, attempt.LeaseExpiresAt ?? DueAtOnce);
            }

            // Nothing after a parked step is claimed until it is resumed, so its deadline, or the poll
            // that comes before it, is the last thing that can make the run due.
            if (attempt.Status == AttemptStatus.Parked)
            {
                return Earlier(earliest, attempt.Wait?.DueAt() ?? DueAtOnce);
            }

            if (attempt.Status != AttemptStatus.Pending) continue;

            earliest = Earlier(earliest, attempt.NextAttemptAt ?? DueAtOnce);

            if (attempt.OnFailure == WorkflowFailurePolicy.Halt) return earliest;
        }

        return earliest;
    }

    private static DateTimeOffset Earlier(DateTimeOffset? current, DateTimeOffset candidate) =>
        current is { } value && value < candidate ? value : candidate;
}

/// <remarks>
/// Stored as a number, so a new value goes on the end. Cancelled is a run somebody stopped, or one
/// whose workflow was switched off or deleted while it waited. Parked is a run with a step waiting
/// for something or for its deadline: it is not finished, holds no lease, and its
/// <see cref="WorkflowRun.NextDueAt"/> is that deadline.
/// </remarks>
public enum RunStatus { Pending, Running, Succeeded, Failed, PartiallyFailed, Cancelled, Parked }

/// <summary>Where the undoing of a rolled back run stands.</summary>
/// <remarks>Numbered explicitly. Marten stores an enum as its number, so a member goes on the end.</remarks>
public enum RunCompensation
{
    /// <summary>A compensation is waiting or in flight.</summary>
    Compensating = 0,

    /// <summary>Every action that succeeded was undone.</summary>
    Compensated = 1,

    /// <summary>
    /// At least one action that succeeded was not undone: it declares no compensation, its
    /// compensation failed or ended Unknown, or the run was stopped before it ran.
    /// </summary>
    Incomplete = 2,
}

/// <summary>Where the compensation of one action stands.</summary>
/// <remarks>
/// The same meanings as <see cref="AttemptStatus"/> where the names match, so Unknown is a
/// compensation that may have arrived and is never retried on its own. Numbered explicitly, as
/// <see cref="RunCompensation"/> is.
/// </remarks>
public enum CompensationStatus
{
    Pending = 0,
    Running = 1,
    Succeeded = 2,
    Failed = 3,
    Unknown = 4,

    /// <summary>The action succeeded and declares nothing that undoes it, so it was not undone.</summary>
    NotDeclared = 5,

    /// <summary>The run was stopped before this compensation started.</summary>
    Cancelled = 6,
}

/// <summary>The undoing of one action that succeeded, collapsed into its current state.</summary>
public class CompensationState
{
    public CompensationStatus Status { get; set; } = CompensationStatus.Pending;

    public int Attempts { get; set; }

    /// <summary>How many of <see cref="Attempts"/> were a lapsed lease taken over, not a try that ended.</summary>
    public int Takeovers { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>Stable across retries of this compensation, and different from the action's own key.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    public string? LeasedBy { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    /// <summary>Why it failed, truncated. Never a response body.</summary>
    public string? Error { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public long? DurationMs { get; set; }

    /// <summary>
    /// True when a configuration test did not run the compensation, because its action does not say it is safe in
    /// one. The status is NotDeclared, <see cref="Error"/> says why, and the run's compensation reads Incomplete, as
    /// the action it would undo was not undone. False for every compensation of a real tenant, and left out of the
    /// stored compensation then.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkippedInTest { get; set; }
}

/// <summary>One action of a run, and every attempt at it collapsed into its current state.</summary>
public class WorkflowActionAttempt
{
    /// <summary>Position in the run. Actions execute in this order.</summary>
    public int Ordinal { get; set; }

    public string ActionType { get; set; } = string.Empty;

    public Dictionary<string, string> Parameters { get; set; } = new();

    /// <summary>Copied from the workflow's action label when the run was queued. Null when it had none.</summary>
    public string? Label { get; set; }

    /// <summary>Copied from the workflow's action when the run was queued.</summary>
    /// <remarks>An attempt stored before this existed reads as Continue.</remarks>
    public WorkflowFailurePolicy OnFailure { get; set; } = WorkflowFailurePolicy.Continue;

    /// <summary>
    /// For a Skipped attempt, the ordinal of the attempt whose failure skipped it. Null for any
    /// other status, and for an attempt skipped because the content no longer exists.
    /// </summary>
    /// <remarks>
    /// What tells the two kinds of Skipped apart. Retrying the attempt named here queues this one
    /// again, and this one cannot be retried on its own while that one has not succeeded.
    /// </remarks>
    public int? HaltedBy { get; set; }

    /// <summary>
    /// True when a configuration test did not run the step, because its action does not say it is safe
    /// in one. The status is Skipped and <see cref="Error"/> names the action. False for every step of a
    /// real tenant, and left out of the stored attempt then.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SkippedInTest { get; set; }

    public AttemptStatus Status { get; set; } = AttemptStatus.Pending;

    public int Attempts { get; set; }

    /// <summary>How many of <see cref="Attempts"/> were a lapsed lease taken over, not a try that ended.</summary>
    public int Takeovers { get; set; }

    /// <summary>The most entries <see cref="History"/> keeps.</summary>
    public const int HistoryCap = 20;

    /// <summary>
    /// What each attempt at this action did, oldest first, newest <see cref="HistoryCap"/> kept.
    /// Empty on an attempt stored before this was kept.
    /// </summary>
    /// <remarks>
    /// <see cref="Attempts"/> stays the counter it was. This is the record behind the counter, since
    /// the fields above are overwritten by every attempt and a success clears the error of the
    /// failures before it. Add through <see cref="RecordAttempt"/> so the cap holds.
    /// </remarks>
    public List<WorkflowAttemptEntry> History { get; set; } = new();

    /// <summary>How many entries have been dropped off the front of <see cref="History"/> by the cap.</summary>
    public int DroppedAttempts { get; set; }

    /// <summary>Appends an entry, dropping the oldest ones past <see cref="HistoryCap"/>.</summary>
    public void RecordAttempt(WorkflowAttemptEntry entry)
    {
        // An attempt stored before history was kept has counted tries with no entries. Those are
        // dropped ones, so the count of what was never recorded stays honest.
        if (History.Count == 0 && DroppedAttempts == 0 && entry.Number > 1)
        {
            DroppedAttempts = entry.Number - 1;
        }

        History.Add(entry);

        var over = History.Count - HistoryCap;
        if (over > 0)
        {
            History.RemoveRange(0, over);
            DroppedAttempts += over;
        }
    }

    /// <summary>
    /// The history to show: <see cref="History"/>, or for an attempt stored before it was kept, one
    /// entry built from the counter and the last outcome. Never written back.
    /// </summary>
    /// <param name="dropped">Entries the list does not hold, which for a synthetic entry is every earlier attempt.</param>
    public IReadOnlyList<WorkflowAttemptEntry> HistoryOrSynthetic(out int dropped)
    {
        if (History.Count > 0 || Attempts <= 0)
        {
            dropped = DroppedAttempts;
            return History;
        }

        dropped = Attempts - 1;
        var finished = CompletedAt;
        return
        [
            new WorkflowAttemptEntry
            {
                Number = Attempts,
                StartedAt = finished is { } at && DurationMs is { } ms ? at - TimeSpan.FromMilliseconds(ms) : null,
                FinishedAt = finished,
                Outcome = Status is AttemptStatus.Pending or AttemptStatus.Running ? AttemptStatus.Failed : Status,
                ResponseStatus = ResponseStatus,
                Error = Error,
                Retryable = Retryable,
                DurationMs = DurationMs,
            },
        ];
    }

    public DateTimeOffset? NextAttemptAt { get; set; }

    /// <summary>
    /// Stable across retries of the same action, derived from the run id and the ordinal.
    /// </summary>
    /// <remarks>
    /// Sent as a header where a provider supports one. A retry without this posts twice, and the
    /// case it matters most for is the one nobody tests: a timeout, where the request may well have
    /// arrived.
    /// </remarks>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>Which node holds this attempt, and until when.</summary>
    /// <remarks>
    /// A lease rather than a lock. The scheduler's advisory lock serialises everything, which is the
    /// wrong shape here: two nodes should work in parallel on different attempts. A node that dies
    /// mid-attempt releases its work when the lease expires, without anything having to notice it
    /// died.
    /// </remarks>
    public string? LeasedBy { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public int? ResponseStatus { get; set; }

    /// <summary>Why it failed, truncated. Never a response body.</summary>
    /// <remarks>
    /// A 401 from an OAuth provider frequently contains the credential that was sent, and this is
    /// stored, served over the API and shown in the admin.
    /// </remarks>
    public string? Error { get; set; }

    /// <summary>
    /// For a Failed attempt, whether the failure was one a retry could fix. Null for any other
    /// status, and for a failure recorded before this was kept.
    /// </summary>
    /// <remarks>
    /// False is a malformed URL, an unknown action type, or a Conditional whose earlier child already
    /// went out: the same on the fifth attempt as the first, or worse. An operator reading the run
    /// needs to tell that apart from a provider outage, and the retry endpoint records which one a
    /// person chose to retry.
    /// </remarks>
    public bool? Retryable { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public long? DurationMs { get; set; }

    /// <summary>Which outputs of this action are kept, copied from the workflow when the run was queued.</summary>
    /// <remarks>Empty on an attempt stored before outputs existed, which keeps nothing.</remarks>
    public List<string> Capture { get; set; } = new();

    /// <summary>
    /// The outputs the action produced that <see cref="Capture"/> names, once it has succeeded. Null
    /// until then, and when it produced none of them.
    /// </summary>
    public Dictionary<string, string>? Outputs { get; set; }

    /// <summary>
    /// The stored files the action declared it made on this run, once it has succeeded. Null until
    /// then, and when it made none. Later actions of the same run may attach these, and no other
    /// file by this route.
    /// </summary>
    /// <remarks>Not served over the API: the ids of private files do not leave the run record.</remarks>
    public List<Guid>? ProducedFiles { get; set; }
    /// <summary>The entries the action created, once it has succeeded. Null until then, and when it reported none.</summary>
    public List<CreatedRef>? Created { get; set; }

    /// <summary>
    /// What this step waits for, or waited for, once it has parked. Null for a step that never did.
    /// </summary>
    /// <remarks>
    /// Kept after the step is resumed, with <see cref="WorkflowWait.ResumedBy"/> set, so the run
    /// says what it waited for and what ended the wait. Served over the API, so it holds no personal
    /// data.
    /// </remarks>
    public WorkflowWait? Wait { get; set; }

    /// <summary>What undoes this action, copied from the workflow when the run was queued. Null when nothing does.</summary>
    public WorkflowCompensation? Compensate { get; set; }

    /// <summary>
    /// The undoing of this action, once the run is rolled back and this action had succeeded. Null
    /// otherwise.
    /// </summary>
    public CompensationState? Compensation { get; set; }
}

/// <summary>One attempt at an action: when it ran, how it ended, and why.</summary>
/// <remarks>
/// The error is redacted and truncated before it is stored here, for the reason it is on the action.
/// </remarks>
public sealed record WorkflowAttemptEntry
{
    /// <summary>Which attempt this was, counting from 1. Matches <see cref="WorkflowActionAttempt.Attempts"/> when it was recorded.</summary>
    public int Number { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    /// <summary>How the attempt ended. A failure the runner queued again is still Failed here.</summary>
    public AttemptStatus Outcome { get; set; }

    public int? ResponseStatus { get; set; }

    public string? Error { get; set; }

    /// <summary>For a Failed entry, whether a retry could change the answer. Null otherwise.</summary>
    public bool? Retryable { get; set; }

    public long? DurationMs { get; set; }
}

/// <summary>
/// Where one action stands.
/// </summary>
/// <remarks>
/// <see cref="Unknown"/> is the one worth explaining. A timeout is not a failure: the request may
/// have arrived and the response may have been lost. Retrying it automatically is how a customer
/// gets two invoices. It is a distinct state, it is never retried on its own, and an operator can
/// retry it by hand having decided that duplicate delivery is the lesser risk.
///
/// <see cref="Cancelled"/> is kept apart from <see cref="Skipped"/> for the same kind of reason.
/// Skipped is the content having gone, which nobody decided. Cancelled is somebody stopping the run
/// before the action started, so a Cancelled action never went out.
///
/// Skipped is also an action that did not run because an earlier one set to halt failed. That one
/// carries <see cref="WorkflowActionAttempt.HaltedBy"/>, and it never went out either.
///
/// <see cref="Parked"/> is a step that ran far enough to say it must wait. It holds no lease and
/// nothing is in flight. It is resumed once, by what it waits for or by its deadline, and then runs
/// again as a Pending attempt. Numbered by position, so it goes on the end.
/// </remarks>
public enum AttemptStatus { Pending, Running, Succeeded, Failed, Unknown, Skipped, Cancelled, Parked }
