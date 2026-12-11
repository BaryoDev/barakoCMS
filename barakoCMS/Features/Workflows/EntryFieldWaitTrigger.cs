using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// A wait trigger core ships: a field of an entry changes, or equals a value. <c>Until</c> is
/// <c>EntryField</c>, <c>Field</c> names the field, <c>Equals</c> is the value it has to hold, and
/// <c>Target</c> and <c>ContentType</c> name the entry as <c>EntryState</c> does.
/// </summary>
/// <remarks>
/// <para>
/// With <c>Equals</c> the wait is met while the stored field equals it, compared by the field's type.
/// Without it the wait is met once the stored field differs from what it held when the step began: the
/// fingerprint taken then is the wait's <see cref="WorkflowWait.Baseline"/>, since a fingerprint of entry
/// data cannot go in <see cref="WorkflowWait.Expect"/>, which the run view serves.
/// </para>
/// <para>
/// The wait is parked on <c>field:</c> and the entry's id, so an update of that entry finds it by one
/// indexed read and waits on the entry's state, which are keyed by the bare id, are not read for it.
/// <c>WorkflowProjection</c> signals it from the events that change data. Every answer is read from the
/// stored entry, never from the event, so a late or repeated signal is harmless. A write that raises no
/// event is not signalled, and the deadline, which asks <see cref="IsMetAsync"/> before it takes the
/// timeout, ends the wait as met instead.
/// </para>
/// <para>
/// A field the run's actor may not read gets the one answer <see cref="NotAField"/> when the step opens,
/// whether the type declares it or not, so the step cannot be used to learn that a hidden field exists or
/// when it changed. While the run waits, a field the type no longer declares, or one the actor may no
/// longer read, is a wait that is not met, so the run ends at its deadline and takes its timeout branch.
/// </para>
/// <para>
/// The person who last saved the workflow is held to the field as well. The save judges them only on the
/// types it can resolve then, and a type created or changed later, or a role taken away, is caught here:
/// when the step opens, a field they may not read gets the same <see cref="NotAField"/> as an undeclared
/// one, and while it waits it is a wait that is not met, so its outcome says nothing about the field. The
/// saver is fixed when the wait opens, and only their rights are read again. A run on a clock is judged
/// as the saver it was queued under, and a workflow with no saver recorded reads as nobody. The actor and the saver are kept in the baseline, after the
/// fingerprint, since the answer may depend on nothing else.
/// </para>
/// </remarks>
internal sealed partial class EntryFieldWaitTrigger(
    IQuerySession session, IPermissionResolver? permissions = null, IServiceProvider? services = null) : IWorkflowWaitTrigger
{
    public const string KindName = "EntryField";

    public const string FieldParameter = "Field";
    public const string EqualsParameter = "Equals";

    /// <summary>The most characters <c>Field</c> may hold, so <c>Field=value</c> fits the wait's expected value.</summary>
    public const int MaxFieldLength = 64;

    /// <summary>The most characters <c>Equals</c> may hold.</summary>
    public const int MaxEqualsLength = 100;

    /// <summary>What a field the step cannot wait on is told, for every reason.</summary>
    internal const string NotAField = "Field is not one this step can wait on.";

    /// <summary>What a save is told when it cannot know which type the step watches.</summary>
    internal const string NeedsAType =
        "A Wait on EntryField needs a known content type: the workflow has to fire on one, or the step has to name its Target and ContentType.";

    private const string KeyPrefix = "field:";

    /// <summary>Between the fingerprint, empty for <c>Equals</c>, the actor's id and the saver's id in a baseline.</summary>
    private const char ActorSeparator = '|';

    public string Kind => KindName;

    public bool ChecksCurrentState => true;

    /// <summary>The key a wait on this entry's fields is parked under, and a signal for it names.</summary>
    public static string KeyOf(Guid entryId) => KeyPrefix + entryId.ToString("N");

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => Check(parameters);

    /// <summary>The refusals for these parameters, which need no session.</summary>
    internal static IReadOnlyList<string> Check(IReadOnlyDictionary<string, string> parameters)
    {
        var errors = new List<string>();

        var field = WaitTargets.Get(parameters, FieldParameter);
        if (string.IsNullOrEmpty(field))
        {
            errors.Add($"{FieldParameter} is required when Until is {KindName}.");
        }
        else if (field.Length > MaxFieldLength || !FieldName().IsMatch(field))
        {
            errors.Add($"{FieldParameter} is a field name of letters, digits and underscore, at most {MaxFieldLength} characters, written out.");
        }

        if (!string.IsNullOrWhiteSpace(WaitTargets.Get(parameters, EqualsParameter)))
        {
            var literal = WaitTargets.Get(parameters, EqualsParameter)!;
            if (literal.Contains("{{", StringComparison.Ordinal))
            {
                // The run view serves it, so a resolved placeholder would put entry data on the wire.
                errors.Add($"{EqualsParameter} is written out and not a placeholder, since the run view shows it.");
            }
            else if (literal.Length > MaxEqualsLength)
            {
                errors.Add($"{EqualsParameter} is at most {MaxEqualsLength} characters.");
            }
        }

        errors.AddRange(WaitTargets.Check(parameters));
        return errors;
    }

    // Ends with \z, since $ also matches before a final line feed and the name would pass with one on it.
    [GeneratedRegex("^[A-Za-z0-9_]+\\z")]
    private static partial Regex FieldName();

    public async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;
        var name = WaitTargets.Get(parameters, FieldParameter);

        if (string.IsNullOrEmpty(name))
        {
            return WorkflowWaitTarget.Refused($"{FieldParameter} is required.");
        }

        var written = WaitTargets.Get(parameters, EqualsParameter);
        var literal = string.IsNullOrWhiteSpace(written) ? null : written;

        var (target, problem) = await WaitTargets.ResolveAsync(session, permissions, context, ct);
        if (target is null)
        {
            return WorkflowWaitTarget.Refused(problem!);
        }

        var definition = await AccountContentTypes.ResolveAsync(session, target.ContentType, ct);
        var declared = definition is null ? null : FieldOf(definition, name);
        var actor = await ActorOfAsync(context, ct);
        var saver = await SaverOfAsync(context, ct);

        // Not declared and not readable are one answer, by the actor or by the saver, and the read is asked
        // before anything about the field is said, its type included. Both users are loaded and the read rule
        // is asked for each, in this order, before anything is decided, and for a name the type does not
        // declare it is asked of a stand-in, so a branch skips none of these steps. A user who no longer exists
        // is not asked, since the load returns nothing first. What the rule itself reads still depends on the
        // field and the user.
        var asked = declared ?? new FieldDefinition { Name = name, DisplayName = name, Type = "string" };
        var typeName = definition?.Name ?? target.ContentType;
        var actorReads = await MayReadAsync(actor, target, typeName, asked, ct);
        var saverReads = await MayReadAsync(saver, target, typeName, asked, ct);
        if (declared is null || !actorReads || !saverReads)
        {
            return WorkflowWaitTarget.Refused(NotAField);
        }

        if (literal is not null && EntryFieldValues.RefusalOf(declared, literal) is { } refused)
        {
            return WorkflowWaitTarget.Refused(refused);
        }

        var stored = await session.LoadAsync<barakoCMS.Models.Content>(target.Id, ct);
        if (stored is null)
        {
            return WorkflowWaitTarget.Refused("The entry no longer exists, so there is nothing to wait on.");
        }

        var changes = literal is null;

        return new WorkflowWaitTarget
        {
            Key = KeyOf(target.Id),
            Expect = changes ? declared.Name : $"{declared.Name}={literal}",
            Description = changes
                ? $"a field '{declared.Name}' of an entry of type '{target.ContentType}' to change"
                : $"a field '{declared.Name}' of an entry of type '{target.ContentType}' to equal the value the step names",
            Baseline = (changes ? EntryFieldValues.Fingerprint(declared, EntryFieldValues.ValueOf(stored, declared.Name)) : "")
                + ActorSeparator + actor.ToString("N") + ActorSeparator + saver.ToString("N"),
        };
    }

    public async Task<bool> IsMetAsync(WorkflowWait wait, CancellationToken ct)
    {
        if (!TryReadKey(wait.Key, out var id) || wait.Expect is null)
        {
            return false;
        }

        var entry = await session.LoadAsync<barakoCMS.Models.Content>(id, ct);
        if (entry is null)
        {
            return false;
        }

        var (name, literal) = SplitExpect(wait.Expect);
        var (fingerprint, actor, saver) = SplitBaseline(wait.Baseline);

        // A field taken off the type, renamed, or no longer readable by the actor is no longer one this
        // wait can read, and that is not a change.
        var definition = await AccountContentTypes.ResolveAsync(session, entry.ContentType, ct);
        var declared = definition is null ? null : FieldOf(definition, name);
        if (declared is null || !await MayReadAsync(actor, entry, definition!, declared, ct))
        {
            return false;
        }

        if (!await MayReadAsync(saver, entry, definition!, declared, ct))
        {
            return false;
        }

        var value = EntryFieldValues.ValueOf(entry, declared.Name);

        return literal is not null
            ? EntryFieldValues.Holds(declared, value, literal)
            : fingerprint is { } baseline
              && !string.Equals(EntryFieldValues.Fingerprint(declared, value), baseline, StringComparison.Ordinal);
    }

    /// <summary>
    /// The fingerprint, the actor and the saver in a baseline. No baseline, or one with no actor or no
    /// saver, reads that one as nobody, who reads only a Public field.
    /// </summary>
    internal static (string? Fingerprint, Guid Actor, Guid Saver) SplitBaseline(string? baseline)
    {
        if (baseline is null)
        {
            return (null, Guid.Empty, Guid.Empty);
        }

        var parts = baseline.Split(ActorSeparator);
        return (parts[0].Length == 0 ? null : parts[0], UserIn(parts, 1), UserIn(parts, 2));
    }

    private static Guid UserIn(string[] parts, int at) =>
        parts.Length > at && Guid.TryParseExact(parts[at], "N", out var id) ? id : Guid.Empty;

    private static FieldDefinition? FieldOf(ContentTypeDefinition definition, string name) =>
        definition.Fields.FirstOrDefault(f => f is not null && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool TryReadKey(string key, out Guid id)
    {
        id = Guid.Empty;

        // An imported run's wait has no key: the export blanks it.
        return !string.IsNullOrEmpty(key)
               && key.StartsWith(KeyPrefix, StringComparison.Ordinal)
               && Guid.TryParseExact(key.AsSpan(KeyPrefix.Length), "N", out id);
    }

    /// <summary>The field name and the literal in an expected value, which is <c>Field</c> or <c>Field=literal</c>.</summary>
    internal static (string Field, string? Literal) SplitExpect(string expect)
    {
        var at = expect.IndexOf('=');
        return at < 0 ? (expect, null) : (expect[..at], expect[(at + 1)..]);
    }

    /// <summary>The user the run reads as: the user it acts as, else the user behind the event, else nobody (an empty id).</summary>
    private async Task<Guid> ActorOfAsync(WorkflowContext context, CancellationToken ct) =>
        context.RunAs
        ?? (services?.GetService(typeof(ITemplateVariableExtractor)) is IWorkflowActor source
            ? await source.ActorOfAsync(context.Content, context.TriggerEvent, context.EventSequence, ct)
            : Guid.Empty);

    /// <summary>
    /// The person the field is read as besides the actor: the user a run on a clock acts as, who is the
    /// saver it was queued under, else the person who last saved the workflow in this tenant, else nobody.
    /// The runner writes <c>WorkflowId</c> over any the step names.
    /// </summary>
    private async Task<Guid> SaverOfAsync(WorkflowContext context, CancellationToken ct)
    {
        if (context.RunAs is { } runAs)
        {
            return runAs;
        }

        if (!Guid.TryParse(context.Parameters.GetValueOrDefault("WorkflowId"), out var id))
        {
            return Guid.Empty;
        }

        var workflow = await session.LoadAsync<WorkflowDefinition>(id, ct);
        return workflow is null ? Guid.Empty : ScheduledRunIdentity.SaverFor(workflow, session) ?? Guid.Empty;
    }

    /// <summary>
    /// Whether the user may read the field on the entry, the rule a saved query holds a run to. Nobody
    /// reads only a Public field, and a user who no longer exists reads nothing.
    /// </summary>
    private Task<bool> MayReadAsync(
        Guid actor, barakoCMS.Models.Content entry, ContentTypeDefinition definition, FieldDefinition field, CancellationToken ct) =>
        MayReadAsync(actor, entry, definition.Name, field, ct);

    private async Task<bool> MayReadAsync(
        Guid actor, barakoCMS.Models.Content entry, string type, FieldDefinition field, CancellationToken ct)
    {
        User? user = null;
        if (actor != Guid.Empty)
        {
            user = await session.LoadAsync<User>(actor, ct);
            if (user is null)
            {
                return false;
            }
        }

        var sensitivity = services?.GetService(typeof(ISensitivityService)) as ISensitivityService;
        return await FieldReadRule.MayReadAsync(user, FieldReadRule.PrincipalOf(user), sensitivity, type, field, entry, ct);
    }
}
