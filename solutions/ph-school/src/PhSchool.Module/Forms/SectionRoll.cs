using PhSchool.Module.Features;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms;
using PhSchool.Rules.Model;
using static PhSchool.Rules.Forms.FormData;

namespace PhSchool.Module.Forms;

/// <summary>An enrolment in a section with its learner.</summary>
internal sealed record SectionMember(Enrolment Enrolment, Learner Learner)
{
    /// <summary>True for somebody who was in this section and is now in another one.</summary>
    public bool Moved { get; init; }

    /// <summary>The first day this learner was not in this section any more, or null while they are here and when nobody recorded it.</summary>
    public DateOnly? GoneOn { get; init; }

    /// <summary>Every time this learner was in this section. None when nobody recorded it.</summary>
    public IReadOnlyList<SectionStay> Stays { get; init; } = [];

    /// <summary>The status as a list of this section shows it.</summary>
    public string Standing => Moved ? "Moved" : Enrolment.Status.ToString();
}

/// <summary>What the forms about one section have in common.</summary>
internal static class SectionRoll
{
    /// <summary>Those who are enrolled or finished the year, by sex and then by name.</summary>
    public static (IReadOnlyList<SectionMember> Boys, IReadOnlyList<SectionMember> Girls) Staying(IReadOnlyList<SectionMember> members) =>
        BySex(members.Where(m => m.Enrolment.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed));

    public static (IReadOnlyList<SectionMember> Boys, IReadOnlyList<SectionMember> Girls) BySex(IEnumerable<SectionMember> members)
    {
        var listed = members
            .OrderBy(m => PersonNames.Display(m.Learner), FilipinoNameOrder.Instance)
            .ThenBy(m => m.Learner.Id, StringComparer.Ordinal)
            .ToLookup(m => m.Learner.Sex);
        return ([.. listed[Sex.Male]], [.. listed[Sex.Female]]);
    }

    public static FormData Counts(int boys, int girls) => Object(("boys", Number(boys)), ("girls", Number(girls)), ("all", Number(boys + girls)));

    /// <summary>The same reason for the boys and for the girls.</summary>
    public static IEnumerable<FormNote> Each(string column, string why) => [new($"boys.{column}", why), new($"girls.{column}", why)];

    public static IEnumerable<FormNote> LeftOut(IReadOnlyList<SectionMember> members)
    {
        var left = members.Count(m => m.Enrolment.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped);
        return left == 0
            ? []
            : [new FormNote("boys", $"{left.Counted("learner")} who left {(left == 1 ? "is" : "are")} not listed. Whether the form should list them has not been checked against an official text.")];
    }

    public const string NoLrn = "These learners have no LRN yet.";

    public static readonly FormNote NoAdviser = new("adviser", "The section names no adviser.");
}
