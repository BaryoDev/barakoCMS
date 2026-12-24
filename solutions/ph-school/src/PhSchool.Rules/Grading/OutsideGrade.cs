#pragma warning disable CS1573 // Only a parameter that needs explaining has a param tag.

namespace PhSchool.Rules.Grading;

/// <summary>
/// A term grade a transferee brings from another school. It is used as it was given: never rounded, raised to
/// the lowest grade or looked up in a table.
/// </summary>
/// <param name="Evidence">The paper that shows the grade.</param>
public sealed record OutsideGrade(string School, int Term, decimal Grade, string Evidence)
{
    internal string? Problem() => this switch
    {
        _ when string.IsNullOrWhiteSpace(School) => $"The grade of term {Term} from another school needs the name of the school.",
        _ when string.IsNullOrWhiteSpace(Evidence) => $"The grade of term {Term} from another school needs its evidence.",
        _ when Grade is < 0 or > 100 || decimal.Truncate(Grade) != Grade =>
            $"The grade of term {Term} from another school must be a whole number from 0 to 100. It is not rounded here.",
        _ => null,
    };
}
