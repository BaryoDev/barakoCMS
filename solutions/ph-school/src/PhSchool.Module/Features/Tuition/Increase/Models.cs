using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Tuition.Increase;

internal sealed class Request
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
}

/// <summary>A tuition increase and what became of it. Amounts are pesos. A null amount has not been entered.</summary>
/// <remarks>
/// <para><c>IsRecorded</c>: False when the school entered no increase for the year, which may be because there was none.</para>
/// <para><c>Flags</c>: What is missing or falls short. It stops nothing.</para>
/// <para><c>Rule</c>: The section that asks a school to keep this record.</para>
/// </remarks>
internal sealed record Response(
    string SchoolYear,
    bool IsRecorded,
    Consultation? Consultation,
    decimal? BroughtIn,
    decimal Used,
    decimal? NotYetUsed,
    IReadOnlyList<Minimum> Minimums,
    IReadOnlyList<Spending> Uses,
    IReadOnlyList<Flag> Flags,
    RuleReference Rule);

internal sealed record Consultation(DateOnly? HeldOn, string? WhoWasTold, string? Evidence);

/// <summary>One minimum. <c>Least</c>, <c>Short</c> and <c>IsMet</c> are null until the amount brought in is entered.</summary>
internal sealed record Minimum(string Use, int Percent, decimal? Least, decimal Used, decimal? Short, bool? IsMet, RuleReference Rule);

internal sealed record Spending(Guid Id, string Use, decimal Amount, DateOnly? SpentOn, string Description, string? Evidence);
