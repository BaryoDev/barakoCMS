using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.ContentType.ChangeField;

/// <summary>One change to one field. Send one of newName, toType or remove, or only displayName.</summary>
internal sealed class Request
{
    /// <summary>A new type. Every entry's value is converted, through <see cref="Mapping"/> first.</summary>
    public string? ToType { get; set; }

    /// <summary>For a convert to a choice, the options the field takes.</summary>
    public List<FieldOption>? Options { get; set; }

    /// <summary>For a convert, stored values as text and what each becomes.</summary>
    public Dictionary<string, string>? Mapping { get; set; }

    /// <summary>Takes the field off the type, and its value off every entry.</summary>
    public bool Remove { get; set; }

    /// <summary>Says yes to a change that drops stored values: a remove, or a convert some values do not survive.</summary>
    public bool AllowDestructive { get; set; }

    /// <summary>A new label. On its own, applied at once: no entry changes.</summary>
    public string? DisplayName { get; set; }

    /// <summary>A new name. Every entry's value moves to it, by a job.</summary>
    public string? NewName { get; set; }

    /// <summary>
    /// Check the change with everything the real one runs and answer with what it would do, starting
    /// no job and storing nothing.
    /// </summary>
    public bool DryRun { get; set; }
}

internal sealed class Response : barakoCMS.Core.Validation.IDryRunResponse
{
    /// <summary>True when this answers a dry run: nothing was changed and no job started.</summary>
    public bool DryRun { get; init; }

    /// <summary>For a dry run, the field before and after: its name for a rename, its type for a convert, its label for a label. Null otherwise.</summary>
    public List<barakoCMS.Core.Validation.FieldDiff>? Changes { get; init; }

    /// <summary>For a dry run of a convert or a remove, how many entries hold a value the change drops.</summary>
    public int? ValuesLost { get; init; }

    /// <summary>
    /// <c>additive</c>, applied at once, or <c>rename</c>, <c>convert</c> or <c>destructive</c>,
    /// applied by the job in <see cref="Change"/>.
    /// </summary>
    public string Classification { get; init; } = string.Empty;

    /// <summary>The job applying the change, or null for a change applied at once.</summary>
    public FieldChangeResponse? Change { get; init; }
}

/// <summary>A field change as it stands.</summary>
internal sealed class FieldChangeResponse
{
    public Guid Id { get; init; }
    public string ContentType { get; init; } = string.Empty;
    public string Field { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;

    /// <summary>The step it is on, from 0, of <see cref="Steps"/>.</summary>
    public int Step { get; init; }

    public int Steps { get; init; }

    /// <summary>Entries rewritten so far.</summary>
    public int Processed { get; init; }

    /// <summary>Entries of the type when the change was asked for.</summary>
    public int Total { get; init; }

    /// <summary>Entries whose value the change drops, counted when it was asked for.</summary>
    public int ValuesLost { get; init; }

    /// <summary>The last failure's kind and code, never its text. Cleared once a batch commits again.</summary>
    public string? Error { get; init; }

    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>When an operator abandoned the change. Null for a change nobody abandoned.</summary>
    public DateTimeOffset? AbandonedAt { get; init; }

    /// <summary>The user or principal id of the operator who abandoned it.</summary>
    public Guid? AbandonedBy { get; init; }

    /// <summary>Entries a recompute skipped because they could not be rewritten. Absent when none were.</summary>
    public int? SkippedCount { get; init; }

    /// <summary>The first skipped entries, with why. Absent when none were.</summary>
    public List<FieldChangeSkipResponse>? Skipped { get; init; }

    /// <summary>For a retry, the change whose skipped entries it recomputes.</summary>
    public Guid? RetryOf { get; init; }

    /// <summary>For a change that completed with skips, the retry started for it.</summary>
    public Guid? RetriedBy { get; init; }

    /// <summary>The wire value of a state. A name lowercased would run the words of a long one together.</summary>
    internal static string StateName(FieldChangeState state) =>
        state == FieldChangeState.CompletedWithSkips ? "completed_with_skips" : state.ToString().ToLowerInvariant();

    public static FieldChangeResponse From(FieldChange c) => new()
    {
        Id = c.Id,
        ContentType = c.ContentType,
        Field = c.Field,
        Kind = c.Kind.ToString().ToLowerInvariant(),
        State = StateName(c.State),
        Step = c.Step,
        Steps = barakoCMS.Infrastructure.Jobs.FieldChanges.Plan(c).Count,
        Processed = c.Processed,
        Total = c.Total,
        ValuesLost = c.ValuesLost,
        Error = barakoCMS.Infrastructure.Jobs.FieldChanges.ServedError(c.Error),
        StartedAt = c.StartedAt,
        CompletedAt = c.CompletedAt,
        AbandonedAt = c.AbandonedAt,
        AbandonedBy = c.AbandonedBy,
        SkippedCount = c.SkippedCount > 0 ? c.SkippedCount : null,
        Skipped = c.Skipped is { Count: > 0 } skipped
            ? skipped.Select(k => new FieldChangeSkipResponse { EntryId = k.EntryId, Reason = k.Reason, At = k.At }).ToList()
            : null,
        RetryOf = c.RetryOf,
        RetriedBy = c.RetriedBy,
    };
}

/// <summary>An entry a recompute skipped.</summary>
internal sealed class FieldChangeSkipResponse
{
    public Guid EntryId { get; init; }

    /// <summary>The exception type that stopped the entry. Never its message or a value.</summary>
    public string Reason { get; init; } = string.Empty;

    public DateTimeOffset At { get; init; }
}

internal sealed class Validator : Validator<Request>
{
    public const int MaxMapping = 500;

    public Validator()
    {
        RuleFor(r => r.DisplayName).MaximumLength(200);
        RuleFor(r => r.NewName).MaximumLength(100)
            .Must(n => n is null || !string.IsNullOrWhiteSpace(n)).WithMessage("A new name cannot be empty.");
        RuleFor(r => r.Mapping).Must(m => m is null || m.Count <= MaxMapping)
            .WithMessage($"A mapping holds at most {MaxMapping} values.");
        RuleFor(r => r).Must(r => new[] { r.NewName is not null, r.ToType is not null, r.Remove }.Count(x => x) <= 1)
            .WithMessage("Send one of newName, toType or remove: one change at a time.");
        RuleFor(r => r.DisplayName).Null().When(r => r.NewName is not null || r.ToType is not null || r.Remove)
            .WithMessage("Send displayName on its own: a label is changed apart from a rename, a convert or a remove.");
    }
}
