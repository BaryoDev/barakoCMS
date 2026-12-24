using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features;

/// <summary>Something a person should look at that did not stop the work.</summary>
internal sealed record Flag(string Code, string Message)
{
    public static IReadOnlyList<Flag> From(IEnumerable<EnrolmentProblem> problems) => [.. problems.Select(p => new Flag(p.Code, p.Message))];

    /// <summary>What is odd about the names of a stored learner, by field.</summary>
    public static IReadOnlyList<Flag> OfNames(EntryReader person) =>
    [
        .. from field in SchoolTypeDefinitions.NamesOfPeople[person.ContentType]
           from problem in PersonNames.Clean(person.Text(field)).Problems
           select new Flag(problem.Code, $"{field}: {problem.Message}"),
    ];

    public static IReadOnlyList<Flag> From(IEnumerable<LedgerProblem> problems) => [.. problems.Select(p => new Flag(p.Code, p.Message))];
}
