using FastEndpoints;
using FluentValidation;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Features.Assistance.Record;

internal sealed class Request
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    /// <summary>Entries dated after this are left out. Today in the Philippines when not given.</summary>
    [QueryParam]
    public DateOnly? AsOf { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
}

/// <summary>All government assistance of one school year, apart from the families' money. Amounts are pesos.</summary>
/// <remarks><c>Rule</c>: The section that asks a school to keep this record.</remarks>
internal sealed record Response(string SchoolYear, DateOnly AsOf, IReadOnlyList<Program> Programs, Amounts Total, RuleReference Rule);

internal sealed record Program(string Code, string? Name, Amounts Total, IReadOnlyList<LearnerAssistance> Learners);

/// <summary>What one learner's account holds for the program, with every entry behind it. The name is null when the caller may not read the learner.</summary>
internal sealed record LearnerAssistance(Guid LearnerId, string? DisplayName, Amounts Total, IReadOnlyList<Line> Lines);

/// <param name="Credited">Taken off what the families owe.</param>
/// <param name="Received">Paid by the program.</param>
/// <param name="Returned">Given back to the program.</param>
/// <param name="Owes">What the program still owes the school.</param>
internal sealed record Amounts(decimal Credited, decimal Received, decimal Returned, decimal Owes);

/// <summary>One entry. A voided one stays, with the void that cancelled it below, and neither counts.</summary>
internal sealed record Line(Guid EntryId, DateOnly Date, string Reference, string Kind, decimal Amount, bool IsVoided, string? Reason)
{
    public static Line From(StatementLine line) => new(
        Guid.Parse(line.Entry.Id), line.Entry.Date, line.Entry.Reference, line.Entry.Kind.ToString(), line.Entry.Amount.Pesos, line.IsVoided, line.Entry.Reason);
}
