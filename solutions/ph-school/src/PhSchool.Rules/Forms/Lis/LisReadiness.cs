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

    // Younger than the youngest in kindergarten and older than any learner we would expect. Wide, so that only a typing error is met.
    private const int YoungestYears = 3;
    private const int OldestYears = 80;

    /// <summary>The findings in the order of the list. <paramref name="learners"/> is one school year, so nobody belongs in it twice.</summary>
    /// <param name="learners">The list.</param>
    /// <param name="year">The school year of the list. Without it a first attendance is only compared with the birth date.</param>
    public static IReadOnlyList<LisFinding> Check(IReadOnlyList<LisLearner> learners, SchoolYear? year = null)
    {
        List<LisFinding> findings = [];
        for (int i = 0; i < learners.Count; i++)
        {
            findings.AddRange([.. Missing(learners[i], i + 1), .. OfNames(learners[i], i + 1), .. Unusual(learners[i], i + 1), .. OfLrn(learners[i], i + 1), .. OfDates(learners[i], i + 1, year)]);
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
            if (Blank(name) || (what == "middle name" && LisNames.IsPlaceholder(name)))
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

    private static IEnumerable<LisFinding> Unusual(LisLearner learner, int place)
    {
        if (LisNames.IsPlaceholder(learner.MiddleName))
        {
            yield return Warning(LisCodes.NameIsPlaceholder, place, "The middle name is a word that stands for no name.",
                "If the learner has a middle name, take it from the birth certificate. If not, ask the Division Planning Officer what to type.",
                LisGuides.Ours("The guide marks the middle name as required and does not say what to type for a learner without one."));
        }

        if (LisNames.HasExtension(learner.FirstName))
        {
            yield return Warning(LisCodes.NameHasExtension, place, "The first name has a name extension in it, such as Jr. or III.",
                "Keep the extension apart from the first name, and look where LIS asks for it.",
                LisGuides.Ours("DepEd's enrolment form asks for the extension apart from the first name. No guide says how LIS compares the two."));
        }
    }

    private static IEnumerable<LisFinding> OfLrn(LisLearner learner, int place)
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

    }

    private static IEnumerable<LisFinding> OfDates(LisLearner learner, int place, SchoolYear? year)
    {
        bool otherYear = learner.FirstAttendance is { } day && year is { } listed && (day.Year < listed.StartYear || day.Year > listed.StartYear + 1);
        if (otherYear)
        {
            yield return Warning(LisCodes.FirstAttendanceUnlikely, place, "The date of first attendance is not in this school year.", "Check the year of the date.",
                LisGuides.Ours("The date of first attendance belongs to the school year of the list. No guide says what LIS checks."));
        }

        DateOnly? start = otherYear || learner.FirstAttendance is null ? (year is { } known ? new DateOnly(known.StartYear, 12, 31) : null) : learner.FirstAttendance;
        if (learner.BirthDate is not { } born || start is not { } first)
        {
            yield break;
        }

        if (born >= first)
        {
            yield return Warning(LisCodes.BirthDateTooLate, place, "The birth date is not before the first day in school.", "Check both dates. The day and the month may be switched.",
                LisGuides.Ours("No guide says what LIS checks here. The two dates cannot both be right."));
        }
        else if (born.Year > first.Year - YoungestYears || born.Year < first.Year - OldestYears)
        {
            yield return Warning(LisCodes.BirthDateUnlikely, place, $"By these dates the learner would be younger than {YoungestYears} or older than {OldestYears} in this school year.",
                "Check the years of the birth date and of the first attendance.", LisGuides.Ours("No guide says what LIS checks here. The limits are ours, and wide on purpose."));
        }
    }

    private static IEnumerable<LisFinding> SameLrn(IReadOnlyList<LisLearner> learners) =>
        from same in Places(learners, learner => Blank(learner.Lrn) ? null : learner.Lrn!.Trim())
        from place in same
        select Error(LisCodes.LrnTwice, place, $"The same LRN is also at {List(same, place)} in the list.",
            "If it is one learner, keep one entry. If not, one LRN is wrong: check both report cards.", LisGuides.EnrolledTwice) with { Others = [.. same.Where(other => other != place)] };

    private static IEnumerable<LisFinding> SamePerson(IReadOnlyList<LisLearner> learners)
    {
        IEnumerable<int[]> alike = Places(learners, learner => learner is { Sex: { } sex, BirthDate: { } born } && LisNames.Loose(learner.LastName).Length > 0 && LisNames.Loose(learner.FirstName).Length > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{LisNames.Loose(learner.LastName)}|{LisNames.Loose(learner.FirstName)}|{sex}|{born:yyyy-MM-dd}")
            : null);
        foreach (int[] same in alike)
        {
            foreach (int place in same)
            {
                LisLearner learner = learners[place - 1];
                int[] equal = [.. same.Where(other => other != place && IsSame(learner, learners[other - 1]))];
                int[] unsure = [.. same.Where(other => other != place && !IsSame(learner, learners[other - 1]) && MayShareMiddleName(learner, learners[other - 1]))];
                if (equal.Length > 0)
                {
                    yield return Error(LisCodes.SamePerson, place, $"The learner at {List(equal, place)} has the same name, sex and birth date.",
                        "If it is one learner, keep one entry. If they are two, LIS cannot register the second: ask the Division Planning Officer to send it to the Central Office.",
                        LisGuides.SameLearner) with { Others = equal };
                }

                if (unsure.Length > 0)
                {
                    yield return Warning(LisCodes.MaybeSamePerson, place, $"The learner at {List(unsure, place)} may be the same one: same birth date, and nearly the same name.",
                        "Compare the two birth certificates. Look for an accent, a dash, a short form such as MA. for MARIA, an extension, or a missing middle name.",
                        LisGuides.Ours("Two spellings can hide that two entries are one learner.")) with { Others = unsure };
                }
            }
        }
    }

    private static bool IsSame(LisLearner one, LisLearner other) =>
        Plain(one.LastName) == Plain(other.LastName) && Plain(one.FirstName) == Plain(other.FirstName) && Plain(one.MiddleName) == Plain(other.MiddleName);

    private static bool MayShareMiddleName(LisLearner one, LisLearner other)
    {
        (string first, string second) = (Middle(one), Middle(other));
        return first == second || first.Length == 0 || second.Length == 0;

        static string Middle(LisLearner learner) => LisNames.IsPlaceholder(learner.MiddleName) ? string.Empty : LisNames.Loose(learner.MiddleName);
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
