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
/// the entry does not. When an earlier link wait of the same run for the same transition and entry has
/// ended, the bound is the end of the latest such wait, so a loop that waits, reopens the entry and waits
/// again is not answered by the first answer. A mark at exactly the bound counts.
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

        // The later of the run's start and the end of the last earlier link wait of this run for the same thing,
        // so a loop (wait, reopen, wait) asks again and is not answered by the first answer.
        var bound = context.EarlierWaitEndedAt is { } ended && ended > started ? ended : started;

        // Not declared, no lifecycle and not readable by the user the run acts as are one answer.
        var lifecycle = (await session.Query<ContentTypeDefinition>().FirstNamedAsync(target.ContentType, ct))?.Lifecycle;
        var declared = lifecycle?.Transitions.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        var mayKnow = await MayKnowAsync(context, target, ct);
        if (declared is null || !mayKnow)
        {
            return WorkflowWaitTarget.Refused(NotATransition);
        }

        return new WorkflowWaitTarget
        {
            Key = KeyOf(target.Id),
            Expect = declared.Name,
            Description = $"a link for the '{declared.Name}' transition on an entry of type '{target.ContentType}' to be answered",
            Baseline = bound.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        };
    }

    public async Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
    {
        if (!TryReadKey(wait.Key, out var id)
            || string.IsNullOrEmpty(wait.Expect)
            || !DateTimeOffset.TryParseExact(wait.Baseline, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var since))
        {
            return false;
        }

        // An erased or missing entry answers nothing, whatever marks are left for its id.
        if (!await session.Query<barakoCMS.Models.Content>().AnyAsync(c => c.Id == id, ct))
        {
            return false;
        }

        var transition = wait.Expect;
        return await session.Query<ActionLinkUse>()
            .AnyAsync(u => u.ContentId == id && u.Transition == transition && u.ConsumedAt >= since, ct);
    }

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
