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
/// A field the run's actor may not read gets the one answer <see cref="NotAField"/>, whether the type
/// declares it or not, so the step cannot be used to learn that a hidden field exists or when it changed.
/// That is checked when the step opens, as the read right on another entry is for <c>EntryState</c>.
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

    private const string KeyPrefix = "field:";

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

        // Not declared and not readable are one answer, and the read is asked before anything about the
        // field is said, its type included.
        if (declared is null || !await MayReadAsync(context, target, definition!, declared, ct))
        {
            return WorkflowWaitTarget.Refused(NotAField);
        }

        if (literal is not null)
        {
            var how = EntryFieldValues.ComparisonOf(declared);
            if (how is null)
            {
                return WorkflowWaitTarget.Refused(
                    $"Equals cannot compare a field of type '{declared.Type}'. Leave it out to wait for the field to change.");
            }

            if (EntryFieldValues.Canonical(how.Value, literal) is null)
            {
                return WorkflowWaitTarget.Refused($"Equals is not a value of type '{declared.Type}'.");
            }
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
            Baseline = changes ? EntryFieldValues.Fingerprint(declared, EntryFieldValues.ValueOf(stored, declared.Name)) : null,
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

        // A field taken off the type, or renamed, is no longer one this wait can read, and a removal is
        // not a change.
        var definition = await AccountContentTypes.ResolveAsync(session, entry.ContentType, ct);
        var declared = definition is null ? null : FieldOf(definition, name);
        if (declared is null)
        {
            return false;
        }

        var value = EntryFieldValues.ValueOf(entry, declared.Name);

        return literal is not null
            ? EntryFieldValues.Holds(declared, value, literal)
            : wait.Baseline is { } baseline
              && !string.Equals(EntryFieldValues.Fingerprint(declared, value), baseline, StringComparison.Ordinal);
    }

    private static FieldDefinition? FieldOf(ContentTypeDefinition definition, string name) =>
        definition.Fields.FirstOrDefault(f => f is not null && string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    private static bool TryReadKey(string key, out Guid id)
    {
        id = Guid.Empty;
        return key.StartsWith(KeyPrefix, StringComparison.Ordinal)
               && Guid.TryParseExact(key.AsSpan(KeyPrefix.Length), "N", out id);
    }

    /// <summary>The field name and the literal in an expected value, which is <c>Field</c> or <c>Field=literal</c>.</summary>
    internal static (string Field, string? Literal) SplitExpect(string expect)
    {
        var at = expect.IndexOf('=');
        return at < 0 ? (expect, null) : (expect[..at], expect[(at + 1)..]);
    }

    /// <summary>
    /// Whether the run's actor may read the field: the user the run acts as, else the user behind the
    /// event, else nobody, and nobody reads only a Public field. The rule a saved query holds a run to.
    /// </summary>
    private async Task<bool> MayReadAsync(
        WorkflowContext context, barakoCMS.Models.Content target, ContentTypeDefinition definition, FieldDefinition field, CancellationToken ct)
    {
        var actor = context.RunAs
            ?? (services?.GetService(typeof(ITemplateVariableExtractor)) is IWorkflowActor source
                ? await source.ActorOfAsync(context.Content, context.TriggerEvent, context.EventSequence, ct)
                : Guid.Empty);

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
        return await FieldReadRule.MayReadAsync(user, FieldReadRule.PrincipalOf(user), sensitivity, definition.Name, field, target, ct);
    }
}
