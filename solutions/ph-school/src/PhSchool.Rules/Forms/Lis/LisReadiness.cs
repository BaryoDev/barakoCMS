using System.Globalization;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;

namespace PhSchool.Rules.Forms.Lis;

/// <summary>
/// Reads a list of learners the way a person encodes it in LIS and says what to put right first. It knows only what
/// DepEd's guides say, so a list without findings can still be refused by LIS.
/// </summary>
public static class LisReadiness
{
    private const string AskFamily = "Take it from the birth certificate or the enrolment form.";
    private const string AskDivision = "If the birth certificate has it this way, ask the Division Planning Officer: DepEd's guide sends these cases to the Central Office.";

    /// <summary>The findings in the order of the list. <paramref name="learners"/> is one school year, so nobody belongs in it twice.</summary>
    public static IReadOnlyList<LisFinding> Check(IReadOnlyList<LisLearner> learners)
    {
        List<LisFinding> findings = [];
        for (int i = 0; i < learners.Count; i++)
        {
            findings.AddRange([.. Missing(learners[i], i + 1), .. OfNames(learners[i], i + 1), .. Odd(learners[i], i + 1)]);
        }

        findings.AddRange([.. SameLrn(learners), .. SamePerson(learners)]);
        return [.. findings.OrderBy(finding => finding.Place)];
    }

    private static IEnumerable<LisFinding> Missing(LisLearner learner, int place)
    {
        (string Code, bool IsMissing, string What, string Action, RuleSource Source)[] fields =
        [
            (LisCodes.LastNameMissing, Blank(learner.LastName), "last name", AskFamily, LisGuides.RequiredFields),
            (LisCodes.FirstNameMissing, Blank(learner.FirstName), "first name", AskFamily, LisGuides.RequiredFields),
            (LisCodes.MiddleNameMissing, Blank(learner.MiddleName), "middle name",
                $"{AskFamily} If the learner really has none, ask the Division Planning Officer what to type: the guide marks it as required and does not say.", LisGuides.RequiredFields),
            (LisCodes.SexMissing, learner.Sex is null, "sex", AskFamily, LisGuides.RequiredFields),
            (LisCodes.BirthDateMissing, learner.BirthDate is null, "birth date", AskFamily, LisGuides.RequiredFields),
            (LisCodes.GradeLevelMissing, learner.GradeLevel is null, "grade level", "Set the grade level: a learner is enrolled into a class.", LisGuides.ClassFirst),
            (LisCodes.SectionMissing, Blank(learner.Section), "section", "Put the learner in a section, and create that class in LIS first.", LisGuides.ClassFirst),
            (LisCodes.FirstAttendanceMissing, learner.FirstAttendance is null, "date of first attendance",
                "Take the first day the learner was present this school year. It is not the day of enrolment.", LisGuides.RequiredFields),
            (LisCodes.MothersMaidenNameMissing, Blank(learner.MothersMaidenName), "mother's maiden name", AskFamily, LisGuides.RequiredFields),
            (LisCodes.GuardianMissing, Blank(learner.GuardianName), "guardian", "Ask the family who the guardian is.", LisGuides.RequiredFields),
            (LisCodes.GuardianRelationshipMissing, Blank(learner.GuardianRelationship), "relationship of the guardian",
                "Ask the family. LIS offers parent, relative and non-relative.", LisGuides.RequiredFields),
        ];
        return fields.Where(field => field.IsMissing).Select(field => Error(field.Code, place, $"The learner has no {field.What}.", field.Action, field.Source));
    }

    private static IEnumerable<LisFinding> OfNames(LisLearner learner, int place)
    {
        foreach ((string what, string? name) in new[] { ("last name", learner.LastName), ("first name", learner.FirstName), ("middle name", learner.MiddleName) })
        {
            if (Blank(name))
            {
                continue;
            }

            if (name!.Any(char.IsDigit))
            {
                yield return Error(LisCodes.NameHasDigit, place, $"The {what} has a digit in it, and LIS takes no digits.", $"Correct a typing error. {AskDivision}", LisGuides.DigitInName);
            }

            if (name!.Count(char.IsLetter) < 2)
            {
                yield return Error(LisCodes.NameTooShort, place, $"The {what} has fewer than two letters, and LIS asks for at least two.",
                    $"Type the whole name, not an initial. {AskDivision}", LisGuides.ShortName);
            }

            if (name!.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && !IsAccent(c)))
            {
                yield return Warning(LisCodes.NameHasMark, place, $"The {what} has a mark in it, such as a dash or a full stop.", $"Try it as the birth certificate has it. {AskDivision}",
                    LisGuides.Ours("The guide says names with special characters are not taken, and does not say which characters it means."));
            }
        }
    }

    private static IEnumerable<LisFinding> Odd(LisLearner learner, int place)
    {
        if (Blank(learner.Lrn))
        {
            yield return Warning(LisCodes.LrnMissing, place, "The learner has no LRN.",
                "Search LIS by name and birth date first, and ask the last school. If there is no record, enrol the learner as new and LIS asks the Division Office for an LRN.", LisGuides.WithoutLrn);
        }
        else if (!Lrn.HasValidFormat(learner.Lrn!.Trim()))
        {
            yield return Error(LisCodes.LrnMalformed, place, "The LRN is not 12 digits.", "Copy it again from the report card or the last school's record.", LisGuides.LrnLength);
        }

        if (learner is { BirthDate: { } born, FirstAttendance: { } first } && born >= first)
        {
            yield return Warning(LisCodes.BirthDateTooLate, place, "The birth date is not before the first day in school.", "Check both dates. The day and the month may be switched.",
                LisGuides.Ours("No guide says what LIS checks here. The two dates cannot both be right."));
        }
    }

    private static IEnumerable<LisFinding> SameLrn(IReadOnlyList<LisLearner> learners) =>
        from same in Places(learners, learner => Blank(learner.Lrn) ? null : learner.Lrn!.Trim())
        from place in same
        select Error(LisCodes.LrnTwice, place, $"The same LRN is also at {List(same, place)} in the list.",
            "If it is one learner, keep one entry. If not, one LRN is wrong: check both report cards.", LisGuides.EnrolledTwice) with { Others = [.. same.Where(other => other != place)] };

    private static IEnumerable<LisFinding> SamePerson(IReadOnlyList<LisLearner> learners)
    {
        IEnumerable<int[]> alike = Places(learners, learner => learner is { Sex: { } sex, BirthDate: { } born } && Plain(learner.LastName).Length > 0 && Plain(learner.FirstName).Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{Plain(learner.LastName)}|{Plain(learner.FirstName)}|{sex}|{born:yyyy-MM-dd}")
            : null);
        foreach (int[] same in alike)
        {
            foreach (int place in same)
            {
                string middle = Plain(learners[place - 1].MiddleName);
                int[] equal = [.. same.Where(other => other != place && Plain(learners[other - 1].MiddleName) == middle)];
                int[] unsure = [.. same.Where(other => Plain(learners[other - 1].MiddleName) != middle && (middle.Length == 0 || Blank(learners[other - 1].MiddleName)))];
                if (equal.Length > 0)
                {
                    yield return Error(LisCodes.SamePerson, place, $"The learner at {List(equal, place)} has the same name, sex and birth date.",
                        "If it is one learner, keep one entry. If they are two, LIS cannot register the second: ask the Division Planning Officer to send it to the Central Office.",
                        LisGuides.SameLearner) with { Others = equal };
                }

                if (unsure.Length > 0)
                {
                    yield return Warning(LisCodes.MaybeSamePerson, place, $"The learner at {List(unsure, place)} may be the same one. Only the middle name is missing in one of them.",
                        "Compare the two birth certificates.", LisGuides.Ours("A missing middle name can hide that two entries are one learner.")) with { Others = unsure };
                }
            }
        }
    }

    private static IEnumerable<int[]> Places(IReadOnlyList<LisLearner> learners, Func<LisLearner, string?> key) =>
        learners.Select((learner, i) => (Key: key(learner), Place: i + 1)).Where(entry => entry.Key is not null)
            .GroupBy(entry => entry.Key, entry => entry.Place, StringComparer.Ordinal).Where(same => same.Count() > 1).Select(same => same.ToArray());

    private static string List(int[] places, int but)
    {
        const int Shown = 5;
        int[] others = [.. places.Where(place => place != but)];
        string text = string.Join(", ", others.Take(Shown).Select(place => $"no. {place}"));
        return others.Length > Shown ? $"{text} and {others.Length - Shown} more" : text;
    }

    private static string Plain(string? name) =>
        string.Join(' ', (PersonNames.Clean(name).Value ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static bool IsAccent(char c) => char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    private static bool Blank(string? text) => string.IsNullOrWhiteSpace(text);

    private static LisFinding Error(string code, int place, string problem, string action, RuleSource source) => new(code, LisSeverity.Error, place, problem, action, source);

    private static LisFinding Warning(string code, int place, string problem, string action, RuleSource source) => new(code, LisSeverity.Warning, place, problem, action, source);
}
