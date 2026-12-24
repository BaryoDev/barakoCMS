using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;

namespace PhSchool.Module.Features;

/// <summary>Something a person should look at that did not stop the work.</summary>
internal sealed record Flag(string Code, string Message)
{
    public static IReadOnlyList<Flag> From(IEnumerable<EnrolmentProblem> problems) => [.. problems.Select(p => new Flag(p.Code, p.Message))];

    public static IReadOnlyList<Flag> From(IEnumerable<LedgerProblem> problems) => [.. problems.Select(p => new Flag(p.Code, p.Message))];
}
