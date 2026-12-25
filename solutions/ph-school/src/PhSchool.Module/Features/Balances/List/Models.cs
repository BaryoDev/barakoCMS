using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Features.Balances.List;

internal sealed class Request : PaginatedRequest
{
    /// <summary>The calendar year the school year starts in.</summary>
    [QueryParam]
    public int SchoolYear { get; set; }

    /// <summary>Entries dated after this are left out. Today in the Philippines when not given.</summary>
    [QueryParam]
    public DateOnly? AsOf { get; set; }

    /// <summary>Only the learners whose enrolment of the year is in this section now. The whole school when not given.</summary>
    [QueryParam]
    public Guid? Section { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.SchoolYear).InclusiveBetween(1900, 2200);
}

/// <summary>One page of family accounts. <c>Totals</c> is of every account asked for and not of the page alone.</summary>
internal sealed class Response : PaginatedResponse<Account>
{
    public string SchoolYear { get; set; } = string.Empty;

    public DateOnly AsOf { get; set; }

    public Amounts Totals { get; set; } = Amounts.From(AgedBalance.Zero);
}

/// <remarks>
/// <c>AlsoChargedForGrades</c>: Other grade levels whose fees of this year still stand on the account, as of now. The learner moved
/// after being charged, and a person decides what no longer applies.
/// </remarks>
internal sealed record Account(Guid LearnerId, string DisplayName, int GradeLevel, string? Section, string Status, Amounts Amounts, IReadOnlyList<int> AlsoChargedForGrades);

/// <summary>
/// Amounts in pesos. The balance is <c>charged - less - paid</c>, and also <c>notDue</c>, the four ages and
/// <c>dueDateNotDecided</c> together, less <c>credit</c>. What earlier years left is not in it.
/// </summary>
internal sealed record Amounts(
    decimal Charged, decimal Less, decimal Paid, decimal Balance, decimal NotDue, decimal Days1To30, decimal Days31To60, decimal Days61To90,
    decimal Over90Days, decimal Overdue, decimal DueDateNotDecided, decimal Credit, decimal FromEarlierYears)
{
    public static Amounts From(AgedBalance b) => new(
        b.Charged.Pesos, b.Less.Pesos, b.Paid.Pesos, b.Balance.Pesos, b.NotDue.Pesos, b.Days1To30.Pesos, b.Days31To60.Pesos, b.Days61To90.Pesos,
        b.Over90Days.Pesos, b.Overdue.Pesos, b.DueDateNotDecided.Pesos, b.Credit.Pesos, b.EarlierYears.Pesos);
}
