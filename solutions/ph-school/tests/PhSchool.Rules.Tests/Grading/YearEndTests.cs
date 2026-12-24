using FluentAssertions;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradingSamples;

namespace PhSchool.Rules.Tests.Grading;

public class FinalGradingTests
{
    [Fact]
    public void The_final_grade_averages_the_rounded_term_grades()
    {
        IReadOnlyList<TermMark> marks = [.. new[] { 80.4m, 80.4m, 81.4m }.Select((initial, i) => TermMark.From(i + 1, FromInitial(initial)))];

        marks.Select(mark => mark.Grade).Should().Equal(80, 80, 81);
        FinalGrading.Compute(Policy(), marks).Value.Grade.Should().Be(80, "the exact initial grades average 80.73, which would give 81");
    }

    [Theory]
    [InlineData(74, 75, 75, 75, true)]
    [InlineData(74, 74, 75, 74, false)]
    public void It_is_rounded_once_and_passes_at_75(int first, int second, int third, int expected, bool passed)
    {
        FinalGradeResult result = FinalGrading.Compute(Policy(), Marks(first, second, third)).Value;

        result.Grade.Should().Be(expected);
        result.Passed.Should().Be(passed);
    }

    [Fact]
    public void A_missing_term_holds_the_final_grade()
    {
        Answer<FinalGradeResult> answer = FinalGrading.Compute(Policy(), [new(1, 90), new(2, 90), new(3, null, "A test is blank.")]);

        answer.State.Should().Be(AnswerState.Held);
        answer.Reasons.Should().Equal("Term 3 has no grade yet. A test is blank.");
        FinalGrading.Compute(Policy(), Marks(90, 90)).State.Should().Be(AnswerState.Held);
    }

    [Fact]
    public void A_subject_of_two_terms_averages_the_two_terms_taught_and_says_it_is_an_assumption()
    {
        FinalGradeResult result = FinalGrading.Compute(Policy(11), Marks(80, 85), [1, 2]).Value;

        result.Grade.Should().Be(83);
        result.OtherReadings.Should().ContainSingle().Which.Grade.Should().Be(82);
        result.Assumptions.Select(a => a.Key).Should().Contain("finalGrade.partYearSubject");
        FinalGrading.Compute(Policy(11), Marks(80, 85, 90), [1, 2]).State.Should().Be(AnswerState.Refused, "term 3 was not taught");
    }

    [Fact]
    public void The_floor_question_is_shown_when_it_changes_the_final_grade()
    {
        TermMark floored = TermMark.From(1, FromInitial(30));
        FinalGradeResult result = FinalGrading.Compute(Policy(), [floored, new(2, 75), new(3, 75)]).Value;

        result.Grade.Should().Be(70);
        result.OtherReadings.Should().ContainSingle(r => r.Key == "reportCard.minimumGrade" && r.Grade == 60);
        FinalGrading.Compute(Policy(choices: new(FloorPlace: FloorPlace.FinalGrade)), Marks(30, 40, 50)).Value.Should()
            .Match<FinalGradeResult>(r => r.Grade == 60 && r.BeforeFloor == 40);
    }

    [Fact]
    public void Letters_are_never_averaged() => FinalGrading.Compute(Policy(1), Marks(80, 80, 80)).State.Should().Be(AnswerState.Refused);
}

public class CompositeGradingTests
{
    private static CompositeResult Mapeh(CompositeOrder order, int?[] arts, int?[] health) => CompositeGrading.Compute(
        Policy(choices: new(CompositeOrder: order)), "MAPEH", [new("Music and Arts", Marks(arts)), new("PE and Health", Marks(health))]).Value;

    [Fact]
    public void The_two_orders_of_averaging_can_differ_by_a_point_and_both_are_shown()
    {
        CompositeResult termsFirst = Mapeh(CompositeOrder.TermsFirst, [74, 75, 74], [75, 74, 74]);
        CompositeResult partsFirst = Mapeh(CompositeOrder.PartsFirst, [74, 75, 74], [75, 74, 74]);

        termsFirst.Terms.Select(term => term.Grade).Should().Equal(75, 75, 74);
        termsFirst.Final.Value.Grade.Should().Be(75);
        termsFirst.OtherOrder.Should().Be(74);
        termsFirst.Final.Value.OtherReadings.Should().Contain(r => r.Key == "mapeh.order" && r.Grade == 74);
        partsFirst.Final.Value.Grade.Should().Be(74);
        partsFirst.OtherOrder.Should().Be(75);
        termsFirst.Final.Value.Passed.Should().BeTrue();
        partsFirst.Final.Value.Passed.Should().BeFalse();
    }

    [Fact]
    public void A_failed_part_does_not_fail_an_area_that_passes()
    {
        CompositeResult result = Mapeh(CompositeOrder.TermsFirst, [70, 70, 70], [82, 82, 82]);

        result.FailedParts.Should().Equal("Music and Arts");
        result.Final.Value.Grade.Should().Be(76);
        result.Final.Value.Passed.Should().BeTrue();
    }

    [Fact]
    public void A_term_with_a_part_missing_is_held_and_the_other_terms_are_not()
    {
        CompositeResult result = Mapeh(CompositeOrder.TermsFirst, [80, 80, null], [90, 90, 90]);

        result.Terms.Select(term => term.Grade).Should().Equal(85, 85, null);
        result.Terms[2].HeldBecause.Should().Contain("Music and Arts");
        result.Final.State.Should().Be(AnswerState.Held);
        result.OtherOrder.Should().BeNull();
    }

    [Fact]
    public void Only_an_area_the_sources_name_is_graded_in_parts()
    {
        CompositePart[] parts = [new("One", Marks(80, 80, 80)), new("Two", Marks(90, 90, 90))];

        CompositeGrading.Compute(Policy(), "Science", parts).State.Should().Be(AnswerState.Refused);
        CompositeGrading.Compute(Policy(11), "Mabisang Komunikasyon", parts).Value.Final.Value.Grade.Should().Be(85);
        CompositeGrading.Compute(Policy(), "MAPEH", parts).Value.Warnings.Should().ContainSingle();
        CompositeGrading.Compute(Policy(), "MAPEH", parts[..1]).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void Parts_that_have_only_final_grades_are_averaged() =>
        CompositeGrading.FromPartFinals(Policy(), "MAPEH", [new("Music and Arts", 70), new("PE and Health", 79)]).Value.Grade.Should().Be(75);
}

public class GeneralAverageTests
{
    [Fact]
    public void Below_senior_high_every_learning_area_counts_the_same()
    {
        GeneralAverageResult result = GeneralAverages.Compute(
            Policy(), [new("English", 80, 9), new("Science", 90, 1), new("MAPEH", 95)]).Value;

        result.Average.Should().Be(88);
        result.TotalUnits.Should().BeNull();
    }

    [Fact]
    public void In_senior_high_the_units_weigh_the_average()
    {
        GeneralAverages.Compute(Policy(11), [new("A", 80, 3), new("B", 90, 1)]).Value.Average.Should().Be(83, "82.5, where the simple average is 85");
        GeneralAverages.Compute(Policy(11), [new("A", 80, 3), new("B", 90, 1)]).Value.OtherReadings.Should().ContainSingle().Which.Grade.Should().Be(82);
    }

    [Fact]
    public void One_missing_unit_stops_the_senior_high_average()
    {
        Answer<GeneralAverageResult> answer = GeneralAverages.Compute(Policy(12), [new("A", 80, 3), new("B", 90)]);

        answer.State.Should().Be(AnswerState.Held);
        answer.Reasons.Should().ContainSingle().Which.Should().StartWith("B has no units");
        GeneralAverages.Compute(Policy(12), [new("A", 80, 3), new("B", 90, 0)]).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void A_part_of_mapeh_cannot_count_on_its_own()
    {
        GeneralAverages.Compute(Policy(), [new("Science", 80), new("Music and Arts", 90)]).State.Should().Be(AnswerState.Refused);
        GeneralAverages.Compute(Policy(), [new("Science", 80), new(" science ", 90)]).State.Should().Be(AnswerState.Refused);
        GeneralAverages.Compute(Policy(), [new("Science", null)]).State.Should().Be(AnswerState.Held);
        GeneralAverages.Compute(Policy(1), [new("Science", 80)]).State.Should().Be(AnswerState.Refused);
    }
}

public class RemedialTests
{
    [Theory]
    [InlineData(70, 75, 73, false)]
    [InlineData(70, 80, 75, true)]
    [InlineData(74, 75, 75, true)]
    [InlineData(74, 74, 74, false)]
    [InlineData(60, 89, 75, true)]
    [InlineData(60, 88, 74, false)]
    public void The_average_must_pass_and_not_the_remedial_mark_alone(int final, int mark, int expected, bool passed)
    {
        RemedialResult result = Remedials.Compute(Policy(), final, mark).Value;

        result.RecomputedFinalGrade.Should().Be(expected);
        result.Passed.Should().Be(passed);
    }

    [Fact]
    public void A_pass_that_rounding_decides_is_flagged()
    {
        Remedials.Compute(Policy(), 74, 75).Value.PassDependsOnRounding.Should().BeTrue();
        Remedials.Compute(Policy(), 70, 80).Value.PassDependsOnRounding.Should().BeFalse();
        RemedialResult exact = Remedials.Compute(Policy(choices: new(RemedialGradeIsRounded: false)), 74, 75).Value;
        exact.Passed.Should().BeFalse();
        exact.PassDependsOnRounding.Should().BeTrue();
        exact.RecomputedFinalGrade.Should().BeNull();
    }

    [Fact]
    public void A_grade_that_passed_has_nothing_to_recompute() =>
        Remedials.Compute(Policy(), 75, 80).State.Should().Be(AnswerState.Refused);
}

public class PromotionTests
{
    private static YearEndArea[] Failing(int count, int? mark = null) =>
        [new("Passed area", 90), .. Enumerable.Range(1, count).Select(i => new YearEndArea($"Failed {i}", 70, mark))];

    [Theory]
    [InlineData(0, PromotionOutcome.Promoted)]
    [InlineData(1, PromotionOutcome.SummerRemedialClass)]
    [InlineData(2, PromotionOutcome.SummerRemedialClass)]
    [InlineData(3, PromotionOutcome.Retained)]
    public void The_number_of_failed_areas_decides(int failed, PromotionOutcome expected)
    {
        Promotions.Decide(Policy(), Failing(failed)).Value.Outcome.Should().Be(expected);
        Promotions.FromCounts(Policy(), failed, null).Value.Outcome.Should().Be(expected);
    }

    [Fact]
    public void A_remedial_mark_of_75_does_not_clear_a_70()
    {
        PromotionResult failed = Promotions.Decide(Policy(), Failing(2, 75)).Value;
        PromotionResult passed = Promotions.Decide(Policy(), Failing(2, 80)).Value;

        failed.Outcome.Should().Be(PromotionOutcome.ConditionallyPromoted);
        failed.BackSubjects.Should().Equal("Failed 1", "Failed 2");
        failed.TermsForBackSubjects.Should().Be(2, "one back subject a term");
        failed.FailedAreas.Should().HaveCount(2);
        passed.Outcome.Should().Be(PromotionOutcome.Promoted);
        passed.BackSubjects.Should().BeEmpty();
        passed.Remedials.Should().HaveCount(2).And.OnlyContain(area => area.Remedial.RecomputedFinalGrade == 75);
    }

    [Fact]
    public void One_of_two_still_failed_leaves_one_back_subject()
    {
        PromotionResult result = Promotions.Decide(
            Policy(), [new("Passed area", 90), new("Cleared", 70, 80), new("Not cleared", 70, 78)]).Value;

        result.Outcome.Should().Be(PromotionOutcome.ConditionallyPromoted);
        result.BackSubjects.Should().Equal("Not cleared");
        result.TermsForBackSubjects.Should().Be(1);
    }

    [Fact]
    public void A_mark_that_is_missing_holds_the_decision()
    {
        Promotions.Decide(Policy(), [new("A", 70, 80), new("B", 70)]).State.Should().Be(AnswerState.Held);
        Promotions.Decide(Policy(), [new("A", 90), new("B", null)]).State.Should().Be(AnswerState.Held);
        Promotions.Decide(Policy(), [new("A", 90, 80)]).State.Should().Be(AnswerState.Refused);
        Promotions.Decide(Policy(), Failing(3, 99)).State.Should().Be(AnswerState.Refused, "three failed areas get no remedial class");
        Promotions.FromCounts(Policy(), 1, 2).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void A_grade_3_retention_waits_for_the_school_head()
    {
        PromotionResult grade3 = Promotions.Decide(Policy(3), Failing(3)).Value;

        grade3.Outcome.Should().Be(PromotionOutcome.Retained);
        grade3.IsFinal.Should().BeFalse();
        Promotions.Decide(Policy(4), Failing(3)).Value.IsFinal.Should().BeTrue();
        Promotions.Decide(Policy(3), Failing(1)).Value.IsFinal.Should().BeTrue();
    }

    [Fact]
    public void A_failed_prerequisite_blocks_the_next_subject_in_senior_high()
    {
        YearEndArea[] areas = [new("First course", 70, 75, ["Second course"]), new("Other course", 80, PrerequisiteOf: ["Third course"])];

        Promotions.Decide(Policy(11), areas).Value.BlockedSubjects.Should().Equal("Second course");
        Promotions.Decide(Policy(11), [areas[0] with { RemedialClassMark = 85 }, areas[1]]).Value.BlockedSubjects.Should().BeEmpty();
    }

    [Fact]
    public void Descriptive_grades_are_decided_by_people()
    {
        KeyStageOneDecision retain = new(true, "Serious difficulty in reading", "Daily reading help since June", new DateOnly(2028, 3, 6));

        Promotions.Decide(Policy(2), Failing(3)).State.Should().Be(AnswerState.Refused);
        KeyStageOne.Problems(Policy(2), retain).Should().BeEmpty();
        KeyStageOne.Problems(Policy(2), new KeyStageOneDecision(false)).Should().BeEmpty();
        KeyStageOne.Problems(Policy(2), retain with { ParentsConsultedOn = null }).Should().ContainSingle();
        KeyStageOne.Problems(Policy(2), retain with { Reason = " " }).Should().ContainSingle();
        KeyStageOne.Problems(Policy(2), retain with { Interventions = null }).Should().ContainSingle();
    }
}

public class AwardTests
{
    private static AwardResult Check(int grade, decimal average, bool record = false, params int[] finals) =>
        Awards.AcademicExcellence(Policy(grade), new("Invented Learner", average, finals, record)).Value;

    [Fact]
    public void Academic_excellence_needs_all_three_conditions()
    {
        Check(7, 90, false, 80, 100).Qualifies.Should().BeTrue();
        Check(7, 89, false, 80, 98).Qualifies.Should().BeFalse();
        Check(7, 95, false, 79, 100).Qualifies.Should().BeFalse();
        Check(7, 95, true, 90, 100).Qualifies.Should().BeFalse();
        Awards.AcademicExcellence(Policy(), new("Invented Learner", 95, [90], null)).State.Should().Be(AnswerState.Held);
    }

    [Fact]
    public void An_average_that_needs_rounding_is_rounded_and_flagged()
    {
        Check(7, 89.5m, false, 85).Should().Match<AwardResult>(r => r.Qualifies && r.DependsOnRounding);
        Check(7, 90, false, 85).DependsOnRounding.Should().BeFalse();
        Check(7, 89.4m, false, 85).Qualifies.Should().BeFalse();
    }

    [Fact]
    public void The_lower_grades_follow_their_own_rule()
    {
        Check(4, 95, false, 95).Should().Match<AwardResult>(r => r.Qualifies && !r.SchoolChooses);
        Check(3, 95, false, 95).Should().Match<AwardResult>(r => r.Qualifies && r.SchoolChooses);
        Check(2, 95, false, 95).Should().Match<AwardResult>(r => !r.Qualifies && !r.SchoolChooses);
    }

    [Fact]
    public void The_list_is_alphabetical_and_not_ranked()
    {
        AwardCandidate Learner(string name, int average) => new(name, average, [90], false);

        Awards.AcademicExcellenceList(Policy(), [Learner("Reyes-X", 99), Learner("Abad-X", 90), Learner("Cruz-X", 89)]).Awardees.Should().Equal("Abad-X", "Reyes-X");
    }

    [Fact]
    public void Every_tie_shares_the_learning_area_award()
    {
        Awards.InLearningArea(Policy(), [new("B", 96), new("A", 96), new("C", 95)]).Value.Should().Equal("A", "B");
        Awards.InLearningArea(Policy(), [new("A", 90), new("B", 80)]).Value.Should().Equal("A");
        Awards.InLearningArea(Policy(), [new("A", 89), new("B", 80)]).Value.Should().BeEmpty();
    }
}

public class AbsenceTests
{
    [Theory]
    [InlineData(200, 40, false)]
    [InlineData(200, 40.5, true)]
    [InlineData(201, 40, false)]
    [InlineData(201, 41, true)]
    public void Exactly_the_limit_is_not_over_it(int classDays, double absent, bool over)
    {
        AbsenceResult result = Absences.Check(Policy(), classDays, (decimal)absent).Value;

        result.OverLimit.Should().Be(over);
        result.SchoolHeadMustDecide.Should().Be(over);
    }

    [Fact]
    public void Parents_are_contacted_at_12_absences()
    {
        Absences.Check(Policy(), 200, 11.5m).Value.ContactParents.Should().BeFalse();
        Absences.Check(Policy(), 200, 12).Value.ContactParents.Should().BeTrue();
    }

    [Fact]
    public void The_school_heads_decision_closes_the_flag_and_needs_its_reason()
    {
        AbsenceDecision exempted = new(true, "Long illness", "Medical certificate", new DateOnly(2028, 1, 10));

        Absences.Check(Policy(), 200, 60, exempted).Value.Should().Match<AbsenceResult>(r => r.OverLimit && !r.SchoolHeadMustDecide);
        Absences.Check(Policy(), 200, 60, exempted with { Document = null }).State.Should().Be(AnswerState.Refused);
        Absences.Check(Policy(), 200, 60, exempted with { Reason = "" }).State.Should().Be(AnswerState.Refused);
        Absences.Check(Policy(), 200, 60, exempted with { Exempted = false, Document = null }).IsGiven.Should().BeTrue();
        Absences.Check(Policy(), 200, 201).State.Should().Be(AnswerState.Refused);
        Absences.Check(Policy(), 0, 0).State.Should().Be(AnswerState.Refused);
        Policy().Absences.FailsAutomatically.Value.Should().BeFalse();
    }
}

public class SchoolCalendarTests
{
    [Fact]
    public void The_first_year_has_201_class_days_and_the_next_has_no_dates_yet()
    {
        SchoolCalendars.For(new SchoolYear(2026)).Value.TotalClassDays.Should().Be(201);
        SchoolCalendars.For(new SchoolYear(2027)).Value.Should().Match<SchoolCalendarFacts>(f => f.TotalClassDays == null && f.Terms.IsOpen);
        SchoolCalendars.For(new SchoolYear(2029)).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void Too_many_class_days_break_the_law_and_too_few_are_a_warning()
    {
        SchoolCalendarFacts facts = SchoolCalendars.For(new SchoolYear(2027)).Value;

        SchoolCalendars.Check(facts, 220, new DateOnly(2027, 6, 7), 3).Should().Match<CalendarCheck>(c => c.Problems.Count == 0 && c.Warnings.Count == 0);
        SchoolCalendars.Check(facts, 221, null, null).Problems.Should().ContainSingle();
        SchoolCalendars.Check(facts, 199, null, null).Should().Match<CalendarCheck>(c => c.Problems.Count == 0 && c.Warnings.Count == 1);
        SchoolCalendars.Check(facts, 200, null, null).Warnings.Should().BeEmpty();
        SchoolCalendars.Check(facts, null, null, 4).Warnings.Should().ContainSingle();
    }

    [Theory]
    [InlineData("2027-06-06", false)]
    [InlineData("2027-06-07", true)]
    [InlineData("2027-08-31", true)]
    [InlineData("2027-09-01", false)]
    public void The_school_year_starts_from_the_first_monday_of_june_to_the_end_of_august(string day, bool allowed) =>
        SchoolCalendars.Check(SchoolCalendars.For(new SchoolYear(2027)).Value, null, DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture), null)
            .Problems.Count.Should().Be(allowed ? 0 : 1);
}
