using System.Globalization;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// A wait trigger core ships: a link for a transition of an entry is answered. <c>Until</c> is
/// <c>ActionLink</c>, <c>Transition</c> names the transition, and <c>Target</c> and <c>ContentType</c> name
/// the entry as <c>EntryState</c> does.
/// </summary>
/// <remarks>
/// <para>
/// A link is a signed token and nothing is stored when one is made, so the wait cannot name one. It
/// waits for what a confirmation leaves: a mark that a link for this transition of this entry was
/// confirmed at or after the moment the run was made. The run's own stored start is the lower bound, read
/// from the context and kept in the wait's <see cref="WorkflowWait.Baseline"/>, so an answer that landed
/// between the step that sent the link and this one still counts, and an answer from an earlier cycle of
/// the entry does not. A mark at exactly the bound counts.
/// </para>
/// <para>
/// When an earlier link wait of the same run for the same entry and transition has ended, the bound is the instant
/// the latest such wait ended, met or timed out (not the end of its step, which runs an <c>OnTimeout</c> branch
/// after it), and a mark also has to be strictly newer than the newest answer such a wait took
/// (<see cref="WorkflowWait.AnsweredAt"/>), so a loop that waits, reopens the entry and waits again is not
/// answered by the first answer. The two are matched on the entry the step resolved (<see cref="EarlierLinkWait"/>).
/// The second rule compares one mark's time with another's, so it holds when the node that ended the first wait
/// and the node that confirmed the link disagree about the time. Both are kept in the wait's baseline.
/// </para>
/// <para>
/// The wait is parked on <c>link:</c> and the entry's id. <c>WorkflowProjection</c> signals it from every
/// transition of the entry, made with a link or not, and each wait reads the marks to know: a transition
/// no link made leaves it parked. An answer is read from the stored marks and never from the event, so a
/// late or repeated signal is harmless. A link that expired, or that stopped working because the entry
/// moved on or the user lost the right, leaves no mark, so the wait ends at its deadline and takes its
/// timeout branch. The token is never read, kept or logged here: only the entry's id, the transition's
/// name and a time are.
/// </para>
/// <para>
/// A transition, an entry or a type the step cannot wait on gets the one answer <see cref="NotATransition"/>
/// or <see cref="WaitTargets.NotAnEntry"/>, so the step cannot be used to learn which transitions a type
/// declares or which entries exist, which is what reading the type allows. A user the run acts as is held
/// to the read right on the type, as <c>Transition</c> does.
/// </para>
/// </remarks>
internal sealed class ActionLinkWaitTrigger(
    IQuerySession session, IPermissionResolver? permissions = null, ActionLinkTokenIssuer? links = null) : IWorkflowWaitTrigger
{
    public const string KindName = "ActionLink";

    public const string TransitionParameter = "Transition";

    /// <summary>The most characters <c>Transition</c> may hold, so it fits the wait's expected value.</summary>
    public const int MaxTransitionLength = 100;

    /// <summary>What a transition the step cannot wait on is told, for every reason.</summary>
    internal const string NotATransition = "Transition is not one this step can wait on.";

    /// <summary>What a step is told when links are off, which no link can answer.</summary>
    internal const string LinksOff = "Action links are not turned on, or no signing key is set, so no link can answer this step.";

    private const string KeyPrefix = "link:";

    public string Kind => KindName;

    public bool ChecksCurrentState => true;

    /// <summary>The key a wait on this entry's links is parked under, and a signal for it names.</summary>
    public static string KeyOf(Guid entryId) => KeyPrefix + entryId.ToString("N");

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => Check(parameters);

    /// <summary>The refusals for these parameters, which need no session.</summary>
    internal static IReadOnlyList<string> Check(IReadOnlyDictionary<string, string> parameters)
    {
        var errors = new List<string>();

        var transition = WaitTargets.Get(parameters, TransitionParameter);
        if (string.IsNullOrWhiteSpace(transition))
        {
            errors.Add($"{TransitionParameter} is required when Until is {KindName}.");
        }
        else if (transition.Contains("{{", StringComparison.Ordinal))
        {
            // The run view serves it, so a resolved placeholder would put entry data on the wire.
            errors.Add($"{TransitionParameter} is written out and not a placeholder, since the run view shows it.");
        }
        else if (transition.Trim().Length > MaxTransitionLength)
        {
            errors.Add($"{TransitionParameter} is at most {MaxTransitionLength} characters.");
        }

        errors.AddRange(WaitTargets.Check(parameters));
        return errors;
    }

    public async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
    {
        var name = WaitTargets.Get(context.Parameters, TransitionParameter)?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return WorkflowWaitTarget.Refused($"{TransitionParameter} is required.");
        }

        if (links is not { Enabled: true })
        {
            return WorkflowWaitTarget.Refused(LinksOff);
        }

        if (context.RunStartedAt is not { } started)
        {
            return WorkflowWaitTarget.Refused("This run has no start time, so there is nothing to tell an answer from an older one.");
        }

        var (target, problem) = await WaitTargets.ResolveAsync(session, permissions, context, ct);
        if (target is null)
        {
            return WorkflowWaitTarget.Refused(problem!);
        }

        // Not declared, no lifecycle and not readable by the user the run acts as are one answer.
        var lifecycle = (await session.Query<ContentTypeDefinition>().FirstNamedAsync(target.ContentType, ct))?.Lifecycle;
        var declared = lifecycle?.Transitions.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        var mayKnow = await MayKnowAsync(context, target, ct);
        if (declared is null || !mayKnow)
        {
            return WorkflowWaitTarget.Refused(NotATransition);
        }

        // Matched on the entry and the transition as resolved here, so a loop (wait, reopen, wait) asks again.
        var key = KeyOf(target.Id);
        var (bound, floor) = EarlierLinkWait.For(context.EarlierLinkWaits, key, declared.Name, started);

        return new WorkflowWaitTarget
        {
            Key = key,
            Expect = declared.Name,
            Description = $"a link for the '{declared.Name}' transition on an entry of type '{target.ContentType}' to be answered",
            Baseline = BaselineOf(bound, floor),
        };
    }

    public async Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
    {
        if (!TryReadKey(wait.Key, out var id)
            || string.IsNullOrEmpty(wait.Expect)
            || !TryReadBaseline(wait.Baseline, out var since, out var floor))
        {
            return false;
        }

        // An erased or missing entry answers nothing, whatever marks are left for its id.
        if (!await session.Query<barakoCMS.Models.Content>().AnyAsync(c => c.Id == id, ct))
        {
            return false;
        }

        // The newest mark is the one that can meet both rules, and it is compared here, not in SQL, so the floor,
        // which is a mark's own stored time, is compared with the same precision that mark was stored with.
        // At or after the bound: a link confirmed at the moment the run began counts. Strictly after the floor: the
        // floor is the time of a mark an earlier wait of this run took, and a mark at that time is that mark.
        return await NewestAnswerAsync(id, wait.Expect, ct) is { } newest
            && newest >= since
            && (floor is null || newest > floor);
    }

    /// <summary>
    /// The wait as the attempt keeps it once the step has ended met: what it waited for, and when the newest link
    /// for its entry and transition was confirmed, so a later link wait of the run asks for a newer one.
    /// </summary>
    /// <remarks>
    /// The newest one now, which is the answer this wait took or one confirmed after it and before the step ended.
    /// A later wait of the run is not met by either, which only makes it stricter.
    /// </remarks>
    internal async Task<WorkflowWait> EndedAsync(WorkflowWait wait, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return new WorkflowWait
        {
            Kind = wait.Kind,
            Key = wait.Key,
            Expect = wait.Expect,
            Description = wait.Description,
            Deadline = wait.Deadline,
            ParkedAt = wait.ParkedAt,
            ResumedBy = wait.ResumedBy ?? WorkflowResume.ConditionMet,
            ResumedAt = wait.ResumedAt ?? now,
            AnsweredAt = TryReadKey(wait.Key, out var id) && !string.IsNullOrEmpty(wait.Expect)
                ? await NewestAnswerAsync(id, wait.Expect, ct)
                : null,
        };
    }

    /// <summary>
    /// When the newest link for this transition of this entry was confirmed, or null when none was. Only the time is
    /// read: the mark's key is the link's id, which the wait never reads.
    /// </summary>
    private async Task<DateTimeOffset?> NewestAnswerAsync(Guid entry, string transition, CancellationToken ct)
    {
        var newest = await session.Query<ActionLinkUse>()
            .Where(u => u.ContentId == entry && u.Transition == transition)
            .OrderByDescending(u => u.ConsumedAt)
            .Select(u => u.ConsumedAt)
            .Take(1)
            .ToListAsync(ct);

        return newest.Count == 0 ? null : newest[0];
    }

    /// <summary>The bound, and the floor after a separator when there is one, as round trip text.</summary>
    internal static string BaselineOf(DateTimeOffset bound, DateTimeOffset? floor) =>
        floor is { } after ? Text(bound) + FloorSeparator + Text(after) : Text(bound);

    private const char FloorSeparator = '|';

    private static string Text(DateTimeOffset instant) => instant.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static bool TryReadBaseline(string? baseline, out DateTimeOffset bound, out DateTimeOffset? floor)
    {
        bound = default;
        floor = null;
        if (string.IsNullOrEmpty(baseline))
        {
            return false;
        }

        var parts = baseline.Split(FloorSeparator);
        if (parts.Length > 2 || !TryReadInstant(parts[0], out bound))
        {
            return false;
        }

        if (parts.Length == 2)
        {
            if (!TryReadInstant(parts[1], out var after))
            {
                return false;
            }

            floor = after;
        }

        return true;
    }

    private static bool TryReadInstant(string text, out DateTimeOffset instant) =>
        DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out instant);

    private static bool TryReadKey(string key, out Guid id)
    {
        id = Guid.Empty;

        // An imported run's wait has no key: the export blanks it.
        return !string.IsNullOrEmpty(key)
               && key.StartsWith(KeyPrefix, StringComparison.Ordinal)
               && Guid.TryParseExact(key.AsSpan(KeyPrefix.Length), "N", out id);
    }

    /// <summary>
    /// Whether the user the run acts as may read the entry's type, which is what lets them know its
    /// transitions. A run that acts as nobody in particular is not asked. The entry of another Target was
    /// asked already, with the answer for a Target.
    /// </summary>
    private async Task<bool> MayKnowAsync(WorkflowContext context, barakoCMS.Models.Content target, CancellationToken ct)
    {
        if (context.RunAs is not { } actor || target.Id != context.Content.Id)
        {
            return true;
        }

        var user = await session.LoadAsync<User>(actor, ct);
        return user is not null && permissions is not null
            && await permissions.CanPerformActionAsync(user, target.ContentType, "read", target, ct);
    }
}
