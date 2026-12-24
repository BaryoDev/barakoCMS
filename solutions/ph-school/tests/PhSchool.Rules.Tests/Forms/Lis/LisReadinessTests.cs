using FluentAssertions;
using PhSchool.Rules.Forms.Lis;
using PhSchool.Rules.Model;
using Xunit;

namespace PhSchool.Rules.Tests.Forms.Lis;

public sealed class LisReadinessTests
{
    private static readonly LisLearner Complete = new(
        "999900000001", "HALIMBAWA", "ANA SUBOK", "KATHANG", Sex.Female, new DateOnly(2014, 3, 5), new GradeLevel(7), "Ilang-Ilang",
        new DateOnly(2027, 6, 7), "INA KATHANG", "LOLA KATHANG", "Relative");

    private static readonly SchoolYear Year = new(2027);

    public static TheoryData<string, LisLearner> OneThingWrong => new()
    {
        { LisCodes.LrnMalformed, Complete with { Lrn = "99990000001" } },
        { LisCodes.LrnMalformed, Complete with { Lrn = "9999-0000-0001" } },
        { LisCodes.LrnMalformed, Complete with { Lrn = "99990000000A" } },
        { LisCodes.LastNameMissing, Complete with { LastName = " " } },
        { LisCodes.FirstNameMissing, Complete with { FirstName = null } },
        { LisCodes.MiddleNameMissing, Complete with { MiddleName = "" } },
        { LisCodes.NameTooShort, Complete with { MiddleName = "K" } },
        { LisCodes.NameHasDigit, Complete with { FirstName = "ANA 2ND" } },
        { LisCodes.SexMissing, Complete with { Sex = null } },
        { LisCodes.BirthDateMissing, Complete with { BirthDate = null } },
        { LisCodes.GradeLevelMissing, Complete with { GradeLevel = null } },
        { LisCodes.SectionMissing, Complete with { Section = "  " } },
        { LisCodes.FirstAttendanceMissing, Complete with { FirstAttendance = null } },
        { LisCodes.MothersMaidenNameMissing, Complete with { MothersMaidenName = null } },
        { LisCodes.GuardianMissing, Complete with { GuardianName = null } },
        { LisCodes.GuardianRelationshipMissing, Complete with { GuardianRelationship = null } },
    };

    public static TheoryData<string, LisLearner> OneThingToLookAt => new()
    {
        { LisCodes.LrnMissing, Complete with { Lrn = null } },
        { LisCodes.LrnMissing, Complete with { Lrn = " " } },
        { LisCodes.NameHasMark, Complete with { LastName = "HALIM-BAWA" } },
        { LisCodes.BirthDateTooLate, Complete with { BirthDate = new DateOnly(2027, 6, 7) } },
        { LisCodes.BirthDateUnlikely, Complete with { BirthDate = new DateOnly(1900, 3, 5) } },
        { LisCodes.BirthDateUnlikely, Complete with { BirthDate = new DateOnly(2025, 3, 5) } },
        { LisCodes.FirstAttendanceUnlikely, Complete with { FirstAttendance = new DateOnly(2099, 6, 7) } },
        { LisCodes.FirstAttendanceUnlikely, Complete with { FirstAttendance = new DateOnly(2026, 6, 8) } },
        { LisCodes.NameIsPlaceholder, Complete with { MiddleName = "None" } },
        { LisCodes.NameIsPlaceholder, Complete with { MiddleName = "N/A" } },
        { LisCodes.NameIsPlaceholder, Complete with { MiddleName = "n a" } },
        { LisCodes.NameHasExtension, Complete with { FirstName = "ANA SUBOK JR" } },
        { LisCodes.NameHasExtension, Complete with { FirstName = "ANA III" } },
    };

    [Theory]
    [MemberData(nameof(OneThingWrong))]
    public void What_a_guide_asks_for_is_an_error_at_the_learners_place(string code, LisLearner learner) => OnlyFinding(learner, code, LisSeverity.Error);

    [Theory]
    [MemberData(nameof(OneThingToLookAt))]
    public void What_LIS_may_take_as_it_is_is_only_a_warning(string code, LisLearner learner) => OnlyFinding(learner, code, LisSeverity.Warning);

    [Theory]
    [InlineData("PEÑA")]
    [InlineData("pen\u0303a")]
    [InlineData("DE LA HALIMBAWA")]
    public void A_name_of_letters_and_spaces_needs_no_look(string lastName) =>
        LisReadiness.Check([Complete with { LastName = lastName }, Other(2)]).Should().BeEmpty();

    [Fact]
    public void Every_place_with_the_same_LRN_is_named_with_the_others()
    {
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([Complete, Other(2), Other(3) with { Lrn = " 999900000001 " }, Other(4) with { Lrn = null }, Other(5) with { Lrn = null }, Other(6) with { Lrn = "999900000001" }]);

        LisFinding[] twice = [.. findings.Where(finding => finding.Code == LisCodes.LrnTwice)];
        twice.Select(finding => (finding.Place, string.Join(' ', finding.Others))).Should().Equal((1, "3 6"), (3, "1 6"), (6, "1 3"));
        twice.Should().OnlyContain(finding => finding.Severity == LisSeverity.Error);
        twice[1].Problem.Should().Contain("no. 1, no. 6");
    }

    [Fact]
    public void A_long_run_of_the_same_LRN_stays_a_short_message()
    {
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([.. Enumerable.Range(1, 9).Select(i => Other(i) with { Lrn = "999900000001" })]);

        findings.Should().HaveCount(9);
        findings[0].Others.Should().HaveCount(8);
        findings[0].Problem.Should().Contain("no. 6 and 3 more");
    }

    [Fact]
    public void The_same_name_sex_and_birth_date_is_an_error_whatever_the_letters_and_spaces()
    {
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([Complete, Complete with { Lrn = "999900000002", LastName = "Halimbawa ", FirstName = "Ana  Subok" }]);

        findings.Select(finding => (finding.Code, finding.Place, finding.Others.Single())).Should().Equal((LisCodes.SamePerson, 1, 2), (LisCodes.SamePerson, 2, 1));
        findings.Should().OnlyContain(finding => finding.Severity == LisSeverity.Error);
    }

    [Fact]
    public void A_missing_middle_name_makes_the_same_learner_only_likely()
    {
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([Complete, Complete with { Lrn = "999900000002", MiddleName = null }]);

        findings.Where(finding => finding.Code == LisCodes.MaybeSamePerson).Select(finding => (finding.Place, finding.Others.Single(), finding.Severity))
            .Should().Equal((1, 2, LisSeverity.Warning), (2, 1, LisSeverity.Warning));
        findings.Should().NotContain(finding => finding.Code == LisCodes.SamePerson);
    }

    [Theory]
    [InlineData("PEÑA", "ANA", "KATHANG", "PENA", "ANA", "KATHANG")]
    [InlineData("PEN\u0303A", "ANA", "KATHANG", "PENA", "ANA", "KATHANG")]
    [InlineData("REYES-CRUZ", "ANA", "KATHANG", "REYES CRUZ", "ANA", "KATHANG")]
    [InlineData("DELA CRUZ", "ANA", "KATHANG", "DE LA CRUZ", "ANA", "KATHANG")]
    [InlineData("SUBOK", "MA. ANA", "KATHANG", "SUBOK", "MARIA ANA", "KATHANG")]
    [InlineData("SUBOK", "MA ANA", "KATHANG", "SUBOK", "Maria Ana", "KATHANG")]
    [InlineData("SUBOK", "ANA JR.", "KATHANG", "SUBOK", "ANA", "KATHANG")]
    [InlineData("SUBOK", "ANA", "NONE", "SUBOK", "ANA", "KATHANG")]
    [InlineData("SUBOK", "ANA", "N/A", "SUBOK", "ANA", null)]
    [InlineData("SUBOK", "ANA", "KATHÁNG", "SUBOK", "ANA", "KATHANG")]
    public void One_learner_under_two_LRNs_and_two_spellings_is_found(string last, string first, string? middle, string otherLast, string otherFirst, string? otherMiddle)
    {
        LisLearner one = Complete with { LastName = last, FirstName = first, MiddleName = middle };
        LisLearner two = one with { Lrn = "999900000002", LastName = otherLast, FirstName = otherFirst, MiddleName = otherMiddle };

        LisFinding[] alike = [.. LisReadiness.Check([one, two], Year).Where(finding => finding.Others.Count > 0)];

        alike.Select(finding => (finding.Code, finding.Place, finding.Others.Single(), finding.Severity)).Should()
            .Equal((LisCodes.MaybeSamePerson, 1, 2, LisSeverity.Warning), (LisCodes.MaybeSamePerson, 2, 1, LisSeverity.Warning));
        LisReadiness.Check([one, two with { BirthDate = new DateOnly(2014, 3, 6) }], Year).Should().NotContain(finding => finding.Others.Count > 0);
    }

    [Theory]
    [InlineData(1900, 2027)]
    [InlineData(2014, 2099)]
    public void An_impossible_year_is_found_without_the_school_year_too(int born, int first) =>
        LisReadiness.Check([Complete with { BirthDate = new DateOnly(born, 3, 5), FirstAttendance = new DateOnly(first, 6, 7) }])
            .Should().ContainSingle().Which.Code.Should().Be(LisCodes.BirthDateUnlikely);

    [Theory]
    [InlineData(2027, 6, 7, 2014)]
    [InlineData(2028, 3, 1, 2024)]
    [InlineData(2027, 6, 7, 1955)]
    public void A_late_enrollee_a_small_child_and_an_old_learner_need_no_look(int year, int month, int day, int born) =>
        LisReadiness.Check([Complete with { BirthDate = new DateOnly(born, 3, 5), FirstAttendance = new DateOnly(year, month, day) }], Year).Should().BeEmpty();

    [Fact]
    public void Learners_who_differ_in_one_part_are_two_learners()
    {
        LisLearner second = Complete with { Lrn = "999900000002" };
        LisLearner[] others =
        [
            second with { Sex = Sex.Male }, second with { BirthDate = new DateOnly(2014, 5, 3) }, second with { FirstName = "ANA" },
            second with { LastName = "HALIMBAWAN" }, second with { MiddleName = "KATHA" },
        ];

        foreach (LisLearner other in others)
        {
            LisReadiness.Check([Complete, other]).Should().BeEmpty();
        }
    }

    [Theory]
    [InlineData("HALIM\u200BBAWA", "ANA")]
    [InlineData("HALIMBAWA", "A\u200BNA")]
    public void Two_names_that_cannot_be_read_are_not_taken_for_one_learner(string lastName, string firstName)
    {
        LisLearner hidden = Complete with { LastName = lastName, FirstName = firstName };

        LisReadiness.Check([hidden, hidden with { Lrn = "999900000002" }]).Select(finding => finding.Code).Should().Equal(LisCodes.NameHasMark, LisCodes.NameHasMark);
    }

    [Fact]
    public void Findings_come_in_the_order_of_the_list_and_an_empty_list_has_none()
    {
        IReadOnlyList<LisFinding> findings = LisReadiness.Check([Complete, Other(2) with { Section = null }, Other(3) with { Lrn = "1", Section = null }, Other(4) with { Lrn = Complete.Lrn }]);

        findings.Select(finding => finding.Place).Should().Equal(1, 2, 3, 3, 4);
        LisReadiness.Check([]).Should().BeEmpty();
    }

    [Fact]
    public void An_error_always_names_a_page_of_DepEd_and_a_guess_of_ours_is_always_a_warning()
    {
        LisFinding[] findings = [.. AllKinds()];

        findings.Select(finding => finding.Code).Distinct().Should().BeEquivalentTo(typeof(LisCodes).GetFields().Select(field => (string)field.GetValue(null)!));
        findings.Where(finding => finding.Source.Status == RuleStatus.Assumption).Should().NotBeEmpty().And.OnlyContain(finding => finding.Severity == LisSeverity.Warning);
        findings.Where(finding => finding.Severity == LisSeverity.Error).Should().NotBeEmpty()
            .And.OnlyContain(finding => finding.Source.Url!.StartsWith("https://support.lis.deped.gov.ph/support/", StringComparison.Ordinal));
    }

    [Fact]
    public void No_message_repeats_what_was_typed_about_a_learner()
    {
        LisFinding[] findings = [.. AllKinds()];

        findings.Should().NotBeEmpty();
        string[] typed = ["9999", "HALIM", "SUBOK", "KATHA", "2014", "ANA ", "INA ", "LOLA"];
        findings.Should().OnlyContain(finding => !typed.Any(word => $"{finding.Problem} {finding.Action}".Contains(word, StringComparison.Ordinal)));
    }

    private static IEnumerable<LisFinding> AllKinds() =>
    [
        .. LisReadiness.Check([.. OneThingWrong.Select(row => row.Data.Item2), .. OneThingToLookAt.Select(row => row.Data.Item2)], Year),
    ];

    private static void OnlyFinding(LisLearner learner, string code, LisSeverity severity)
    {
        LisFinding finding = LisReadiness.Check([Other(2), learner], Year).Should().ContainSingle().Subject;

        (finding.Code, finding.Severity, finding.Place).Should().Be((code, severity, 2));
        finding.Action.Should().NotBeEmpty();
        finding.Others.Should().BeEmpty();
    }

    private static LisLearner Other(int number) =>
        Complete with { Lrn = $"9999000009{number:00}", FirstName = $"SUBOK {new string((char)('A' + number), 5)}" };
}
