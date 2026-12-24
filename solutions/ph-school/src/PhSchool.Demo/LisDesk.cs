using System.Globalization;
using PhSchool.Rules.Forms.Lis;
using PhSchool.Rules.Model;

namespace PhSchool.Demo;

/// <summary>Reads the made-up class the way a person types it into LIS, and says what to put right first.</summary>
internal static class LisDesk
{
    /// <summary>What the findings of one code have in common, where the finding itself says more than that.</summary>
    private static readonly Dictionary<string, string> Headings = new()
    {
        [LisCodes.NameHasDigit] = "A name has a digit in it.",
        [LisCodes.NameTooShort] = "A name has fewer than two letters.",
        [LisCodes.NameHasMark] = "A name has a mark in it, such as a dash or a full stop.",
        [LisCodes.LrnTwice] = "The same LRN is in the list twice.",
        [LisCodes.SamePerson] = "Two entries have the same name, sex and birth date.",
        [LisCodes.MaybeSamePerson] = "Two entries may be the same learner: same birth date, and nearly the same name.",
    };

    public static LisReport Check(DemoState state)
    {
        Learner[] listed = [.. ClassSheets.ClassList(state).Select(x => x.Learner)];
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([.. listed.Select(learner => Encoded(state, learner))], state.Section.SchoolYear);
        return new LisReport(
            listed.Length,
            findings.Count(finding => finding.Severity == LisSeverity.Error),
            findings.Count(finding => finding.Severity == LisSeverity.Warning),
            [
                .. findings.GroupBy(finding => finding.Code, StringComparer.Ordinal)
                    .OrderByDescending(group => group.First().Severity).ThenByDescending(group => Places(group).Length)
                    .Select(group => Group(group, listed)),
            ]);
    }

    private static LisGroup Group(IGrouping<string, LisFinding> group, Learner[] listed)
    {
        LisFinding first = group.First();
        int[] places = Places(group);
        return new LisGroup(
            group.Key,
            first.Severity,
            Headings.GetValueOrDefault(group.Key, first.Problem),
            first.Action,
            first.Source.Status == Rules.RuleStatus.OfficialText ? $"{first.Source.Instrument}, {first.Source.Paragraph}" : first.Source.Instrument,
            places.Length == listed.Length && places.Length > 1,
            [.. places.Select(place => $"{place.ToString(CultureInfo.InvariantCulture)}. {PersonNames.Display(listed[place - 1])}{Own(group, place)}")]);
    }

    private static int[] Places(IEnumerable<LisFinding> findings) => [.. findings.Select(finding => finding.Place).Distinct().Order()];

    private static string Own(IGrouping<string, LisFinding> group, int place) =>
        Headings.ContainsKey(group.Key) ? $": {string.Join(' ', group.Where(finding => finding.Place == place).Select(finding => finding.Problem))}" : "";

    /// <summary>The page asks nobody for a mother or a guardian, so the check says that they are missing.</summary>
    private static LisLearner Encoded(DemoState state, Learner learner) => new(
        learner.Lrn, learner.LastName, learner.FirstName, learner.MiddleName, learner.Sex, learner.BirthDate, state.Section.GradeLevel, state.Section.Name,
        FirstAttendance: state.Days.Where(day => day.Marks.TryGetValue(learner.Id, out Mark mark) && mark != Mark.Absent).Select(day => (DateOnly?)day.Date).FirstOrDefault(),
        MothersMaidenName: null, GuardianName: null, GuardianRelationship: null);
}
