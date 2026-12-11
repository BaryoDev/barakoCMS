using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>The bounds of one <see cref="WorkflowRunner.DrainAsync"/>. Both are reported in its result.</summary>
internal sealed record WorkflowDrainLimits
{
    /// <summary>Attempts a drain may make when the caller names no number. What the actions of one test case need, with room to spare.</summary>
    public const int DefaultMaxAttempts = 50;

    /// <summary>The most attempts a caller may ask for.</summary>
    public const int MaxAttemptsCeiling = 500;

    /// <summary>How long a drain may take when the caller names no time. What one test case needs, with room to spare.</summary>
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(20);

    /// <summary>The longest a caller may ask for.</summary>
    public static readonly TimeSpan DeadlineCeiling = TimeSpan.FromMinutes(5);

    /// <summary>The most attempts of every run together, retries and takeovers included.</summary>
    public int MaxAttempts { get; init; } = DefaultMaxAttempts;

    /// <summary>The most time a drain takes, counted from its start. An attempt still running at the end is told to stop.</summary>
    public TimeSpan Deadline { get; init; } = DefaultDeadline;

    internal void Validate()
    {
        if (MaxAttempts is < 1 or > MaxAttemptsCeiling)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxAttempts), MaxAttempts, $"A drain makes between 1 and {MaxAttemptsCeiling} attempts.");
        }

        if (Deadline < TimeSpan.Zero || Deadline > DeadlineCeiling)
        {
            throw new ArgumentOutOfRangeException(nameof(Deadline), Deadline, $"A drain takes between zero and {DeadlineCeiling.TotalSeconds:0} seconds.");
        }
    }
}

/// <summary>Why a drain ended.</summary>
internal enum DrainStop
{
    /// <summary>Nothing of the tenant was left that the claim would take.</summary>
    Idle,

    /// <summary>
    /// <see cref="WorkflowDrainLimits.MaxAttempts"/> attempts were made and a run the claim would take, or cancel,
    /// was still there.
    /// </summary>
    AttemptCap,

    /// <summary><see cref="WorkflowDrainLimits.Deadline"/> passed.</summary>
    Deadline,

    /// <summary>The caller's token was cancelled.</summary>
    Cancelled,

    /// <summary>
    /// Nothing more could be claimed, but a run was passed over (another worker holds it, or a claim was lost to
    /// another) and is listed in <see cref="WorkflowDrainResult.Unfinished"/>.
    /// </summary>
    Held,
}

/// <summary>What a parked run waits for.</summary>
internal enum ParkedAs
{
    /// <summary>A Wait step: an entry state or another trigger a signal or the deadline ends.</summary>
    Wait,

    /// <summary>A Decision step: a named person's answer.</summary>
    Decision,

    /// <summary>A step that handed its work to an outside service and waits for it to call back.</summary>
    Callback,
}

/// <summary>A run the drain claimed or passed over, as it stood when the drain ended.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Status">The run's status when the drain ended.</param>
/// <param name="Attempts">How many attempts of the run this drain made.</param>
internal sealed record DrainedRun(Guid RunId, RunStatus Status, int Attempts);

/// <summary>A run left parked, and what it waits for. The drain never moves time, so none of these was answered.</summary>
/// <param name="RunId">The run.</param>
/// <param name="Step">The ordinal of the parked step.</param>
/// <param name="Kind">Which sort of wait it is.</param>
/// <param name="WaitKind">The trigger's own kind, as the wait stores it.</param>
/// <param name="Key">What the wait watches. For a callback it is a hash, never the address.</param>
/// <param name="Deadline">When the wait ends on its own.</param>
internal sealed record ParkedRun(Guid RunId, int Step, ParkedAs Kind, string WaitKind, string Key, DateTimeOffset Deadline);

/// <summary>What a drain did and why it stopped.</summary>
/// <param name="Tenant">The tenant that was drained, as a slug.</param>
/// <param name="Stopped">Why the drain ended.</param>
/// <param name="Attempts">Attempts made, retries and takeovers included.</param>
/// <param name="MaxAttempts">The cap on attempts the drain ran under.</param>
/// <param name="Deadline">The time the drain ran under.</param>
/// <param name="Runs">Every run the drain claimed or passed over, as each stood at the end.</param>
/// <param name="Parked">
/// Every run of the tenant that was parked at the end, the ones this drain did not touch too, oldest first and at most
/// <see cref="WorkflowRunner.MaxParkedReported"/>.
/// </param>
/// <param name="ParkedTruncated">Whether more runs were parked than <paramref name="Parked"/> lists.</param>
internal sealed record WorkflowDrainResult(
    string Tenant, DrainStop Stopped, int Attempts, int MaxAttempts, TimeSpan Deadline,
    IReadOnlyList<DrainedRun> Runs, IReadOnlyList<ParkedRun> Parked, bool ParkedTruncated)
{
    /// <summary>Runs that ended with every step done.</summary>
    public IReadOnlyList<DrainedRun> Completed => Runs.Where(r => r.Status == RunStatus.Succeeded).ToList();

    /// <summary>Runs that ended with a step failed, or some of them.</summary>
    public IReadOnlyList<DrainedRun> Failed =>
        Runs.Where(r => r.Status is RunStatus.Failed or RunStatus.PartiallyFailed).ToList();

    /// <summary>Runs still pending or running when the drain ended: a cap, the deadline or a cancel, or a run another worker holds.</summary>
    public IReadOnlyList<DrainedRun> Unfinished =>
        Runs.Where(r => r.Status is RunStatus.Pending or RunStatus.Running).ToList();

    /// <summary>The reason in words, with the number that was reached.</summary>
    public string Why => Stopped switch
    {
        DrainStop.Idle => "Nothing was left to claim.",
        DrainStop.AttemptCap => $"Stopped at the cap of {MaxAttempts} attempts with work left.",
        DrainStop.Deadline => $"Stopped at the deadline of {Deadline.TotalSeconds:0.###} seconds.",
        DrainStop.Held => "Nothing more could be claimed, and a run that was passed over is still held.",
        _ => "Stopped because the caller cancelled.",
    };
}
