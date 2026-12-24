using FluentAssertions;
using PhSchool.Rules.Grading;
using Xunit;
using static PhSchool.Rules.Tests.Grading.GradingSamples;

namespace PhSchool.Rules.Tests.Grading;

public class TermGradingTests
{
    private static ComponentStep Step(TermGradeResult result, GradeComponent component) =>
        result.Components.Single(step => step.Component == component);

    [Fact]
    public void Scores_of_a_component_are_pooled_and_not_averaged_as_percentages()
    {
        TermGradeResult result = TermGrading.FromScores(
            Policy(), LearningAreaGroup.Academic, Scores() with { WrittenWorks = [Of(10, 10), Of(0, 30), Of(10, 10)] });

        Step(result, GradeComponent.WrittenWorks).Percentage.Should().Be((ExactNumber)40, "20 of 50, and not the average of 100, 0 and 100");
    }

    [Fact]
    public void Each_examination_counts_by_its_share_and_not_by_its_items()
    {
        TermGradeResult result = TermGrading.FromScores(
            Policy(), LearningAreaGroup.Academic, Scores() with { FirstSummative = Of(10, 10), SecondSummative = Of(0, 10), TermExam = Of(40, 80) });

        Step(result, GradeComponent.Examinations).Percentage.Should().Be((ExactNumber)50, "30 for the first, 0 for the second, 20 for the term exam");
        Step(result, GradeComponent.Examinations).ExamParts.Should().HaveCount(3);
    }

    [Fact]
    public void The_working_shows_every_step()
    {
        TermGradeResult result = Term(90, 80, 70);

        result.Components.Select(step => step.WeightedScore!.Value.ToString()).Should().Equal("18", "40", "21");
        result.InitialGrade.Should().Be((ExactNumber)79);
        result.TermGrade.Should().Be(79);
        result.Descriptor!.English.Should().Be("Connecting");
        Term(90, 80, 70, group: LearningAreaGroup.Mapeh).TermGrade.Should().Be(80, "18, 48 and 14");
    }

    [Theory]
    [InlineData("74.4", 74)]
    [InlineData("74.49", 74)]
    [InlineData("74.5", 75)]
    [InlineData("75.5", 76)]
    [InlineData("76.5", 77)]
    public void An_initial_grade_is_rounded_once_with_a_half_going_up(string initial, int expected) =>
        FromInitial(decimal.Parse(initial, System.Globalization.CultureInfo.InvariantCulture)).TermGrade.Should().Be(expected);

    [Fact]
    public void Scores_in_sevenths_that_make_an_exact_half_go_up()
    {
        TermGradeResult result = TermGrading.FromScores(
            Policy(),
            LearningAreaGroup.Academic,
            new TermScores([Of(2, 7)], [Of(31, 35)], Of(17, 20), Of(17, 20), Of(17, 20)));

        result.InitialGrade.Should().Be(ExactNumber.From(75.5m));
        result.TermGrade.Should().Be(76, "the same sum in decimals ends in 75.4999 and gives 75");
    }

    [Fact]
    public void Rounding_every_step_first_can_move_the_grade_and_the_result_says_so()
    {
        TermScores scores = Scores() with
        {
            WrittenWorks = [Of(2, 3)],
            PerformanceTasks = [Of(43, 60)],
            FirstSummative = Of(847, 1000),
            SecondSummative = Of(847, 1000),
            TermExam = Of(847, 1000),
        };

        TermGradeResult exact = TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, scores);
        TermGradeResult stepwise = TermGrading.FromScores(
            Policy(choices: new(IntermediateRounding: IntermediateRounding.TwoDecimals)), LearningAreaGroup.Academic, scores);

        exact.InitialGrade!.Value.ToDecimal(4).Should().Be(74.5767m);
        exact.OtherReadings.Should().BeEmpty();
        stepwise.InitialGrade.Should().Be(ExactNumber.From(74.58m), "13.33 and 35.84 and 25.41");
    }

    [Fact]
    public void Two_decimals_at_every_step_round_the_weighted_score_as_well()
    {
        TermGradeResult result = Term(33.33m, 33.33m, 33.35m, new(IntermediateRounding: IntermediateRounding.TwoDecimals));

        result.Components.Should().HaveCount(3);
        result.Components[0].WeightedScore.Should().Be(ExactNumber.From(6.67m), "6.666 rounded");
        result.Components[2].WeightedScore.Should().Be(ExactNumber.From(10.01m), "10.005 rounded");
    }

    [Theory]
    [InlineData(HalfRounding.Up)]
    [InlineData(HalfRounding.Down)]
    public void The_other_way_a_half_goes_is_shown_whichever_the_school_chose(HalfRounding half)
    {
        SchoolChoices choices = new(HalfRounding: half);
        TermGradeResult[] results = [FromInitial(84.5m, choices: choices), Term(84.5m, 84.5m, 84.5m, choices)];

        results.Should().OnlyContain(result => result.OtherReadings.Any(other => other.Key == "rounding.half" && other.Grade == (half == HalfRounding.Up ? 84 : 85)));
    }

    [Theory]
    [InlineData(2, 2, 1)]
    [InlineData(3, 2, 0)]
    [InlineData(5, 3, 0)]
    [InlineData(6, 3, 1)]
    [InlineData(5, 4, 1)]
    [InlineData(5, 1, 1)]
    public void A_number_of_scores_outside_the_usual_is_a_warning(int written, int performance, int warnings) =>
        TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, Scores() with
        {
            WrittenWorks = [.. Enumerable.Repeat(Of(8, 10), written)],
            PerformanceTasks = [.. Enumerable.Repeat(Of(8, 10), performance)],
        }).Warnings.Should().HaveCount(warnings);

    [Fact]
    public void Both_answers_to_the_rounding_question_are_shown_when_they_differ()
    {
        TermGradeResult result = TermGrading.FromPercentages(
            Policy(), LearningAreaGroup.Academic, new TermPercentages(74.496m, 74.496m, 74.496m));

        result.TermGrade.Should().Be(74);
        result.OtherReadings.Should().ContainSingle(reading => reading.Key == "rounding.intermediate" && reading.Grade == 75);
        result.Assumptions.Select(a => a.Key).Should().Contain(["rounding.intermediate", "rounding.half"]);
    }

    [Fact]
    public void An_exact_half_is_flagged_and_a_clear_grade_is_not()
    {
        FromInitial(74.5m).OtherReadings.Should().ContainSingle().Which.Should().Match<OtherReading>(r => r.Key == "rounding.half" && r.Grade == 74);
        FromInitial(74.5m, choices: new(HalfRounding: HalfRounding.Down)).TermGrade.Should().Be(74);
        FromInitial(74.6m).OtherReadings.Should().BeEmpty();
    }

    [Fact]
    public void A_term_with_a_blank_is_held_and_has_no_grade()
    {
        TermGradeResult result = TermGrading.FromScores(
            Policy(), LearningAreaGroup.Academic, Scores() with { WrittenWorks = [Of(8, 10), RawScore.Blank(10), Of(8, 10)] });

        result.State.Should().Be(AnswerState.Held);
        result.TermGrade.Should().BeNull();
        result.Reasons.Should().ContainSingle().Which.Should().Contain("score 2").And.Contain("not recorded");
        Step(result, GradeComponent.PerformanceTasks).Percentage.Should().Be((ExactNumber)80, "the rest of the working stays visible");
    }

    [Fact]
    public void An_excused_score_leaves_both_totals_and_a_zero_stays_in_both()
    {
        TermScores With(RawScore score) => Scores() with { WrittenWorks = [Of(9, 10), Of(9, 10), score] };
        TermGradeResult excused = TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, With(RawScore.Excused(20, "Sick", "Invented Head")));
        TermGradeResult zero = TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, With(Of(0, 20)));

        Step(excused, GradeComponent.WrittenWorks).HighestTotal.Should().Be(20);
        Step(excused, GradeComponent.WrittenWorks).Percentage.Should().Be((ExactNumber)90);
        Step(zero, GradeComponent.WrittenWorks).HighestTotal.Should().Be(40);
        Step(zero, GradeComponent.WrittenWorks).Percentage.Should().Be((ExactNumber)45);
        excused.Assumptions.Select(a => a.Key).Should().Contain("score.excused").And.NotContain("score.zero");
        zero.Assumptions.Select(a => a.Key).Should().Contain("score.zero").And.NotContain("score.excused");
        excused.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void An_excused_score_without_a_reason_is_a_warning() =>
        TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, Scores() with { WrittenWorks = [Of(9, 10), Of(9, 10), RawScore.Excused(10)] })
            .Warnings.Should().ContainSingle().Which.Should().Contain("without a reason");

    [Fact]
    public void An_empty_component_holds_the_term_and_its_weight_is_not_shared_out()
    {
        TermScores[] empties =
        [
            Scores() with { WrittenWorks = [] },
            Scores() with { PerformanceTasks = [RawScore.Excused(50, "Sick", "Invented Head")] },
            Scores() with { SecondSummative = null },
            Scores() with { TermExam = RawScore.Excused(50, "Sick", "Invented Head") },
        ];

        foreach (TermScores scores in empties)
        {
            TermGradeResult result = TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, scores);
            result.State.Should().Be(AnswerState.Held);
            result.TermGrade.Should().BeNull();
            result.Reasons.Should().ContainSingle();
        }
    }

    [Fact]
    public void Impossible_scores_are_refused()
    {
        RawScore[] wrong = [Of(11, 10), Of(-1, 10), Of(0, 0), Of(5, -5), RawScore.Blank(0)];

        foreach (RawScore score in wrong)
        {
            TermGradeResult result = TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, Scores() with { FirstSummative = score });
            result.State.Should().Be(AnswerState.Refused);
            result.TermGrade.Should().BeNull();
            result.Reasons.Should().ContainSingle().Which.Should().StartWith("Summative Test 1");
        }

        TermGrading.FromScores(Policy(), LearningAreaGroup.Academic, Scores() with { FirstSummative = Of(20, 20) }).State.Should().Be(AnswerState.Given);
    }

    [Fact]
    public void An_examination_that_does_not_count_is_refused_and_not_ignored()
    {
        TermScores noExams = Scores() with { FirstSummative = null, SecondSummative = null, TermExam = null };

        TermGrading.FromScores(Policy(12), LearningAreaGroup.ShsWorkImmersion, Scores()).State.Should().Be(AnswerState.Refused);
        TermGrading.FromScores(Policy(12), LearningAreaGroup.ShsWorkImmersion, noExams).TermGrade.Should().Be(80);
        TermGrading.FromScores(Policy(12), LearningAreaGroup.ShsFieldArtsCreative, Scores()).State.Should().Be(AnswerState.Refused);
        TermGradeResult termExamOnly = TermGrading.FromScores(
            Policy(12), LearningAreaGroup.ShsFieldArtsCreative, noExams with { TermExam = Of(20, 50) });
        termExamOnly.InitialGrade.Should().Be((ExactNumber)74, "12, 56 and the full 15 at 40 percent");
        termExamOnly.Assumptions.Select(a => a.Key).Should().Contain("ex.termExamOnly");
    }

    [Theory]
    [InlineData(59, 60, true)]
    [InlineData(60, 60, false)]
    [InlineData(61, 61, false)]
    [InlineData(0, 60, true)]
    public void The_lowest_grade_is_60_and_the_worked_out_grade_stays_beside_it(int initial, int expected, bool floored)
    {
        TermGradeResult result = FromInitial(initial);

        result.TermGrade.Should().Be(expected);
        result.GradeBeforeFloor.Should().Be(initial);
        result.FloorUsed.Should().Be(floored);
        result.OtherReadings.Any(reading => reading.Key == "reportCard.minimumGrade" && reading.Grade == initial).Should().Be(floored);
        result.Assumptions.Any(a => a.Key == "reportCard.minimumGradePlace").Should().Be(floored);
    }

    [Fact]
    public void The_floor_applies_only_where_the_school_put_it()
    {
        FromInitial(41, choices: new(FloorPlace: FloorPlace.PrintedCard)).TermGrade.Should().Be(41);
        FromInitial(41, choices: new(FloorPlace: FloorPlace.FinalGrade)).TermGrade.Should().Be(41);
        FromInitial(41, choices: new(FloorPlace: FloorPlace.Nowhere)).TermGrade.Should().Be(41);
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData("99.50", 100)]
    [InlineData("99.49", 99)]
    [InlineData("98.32", 99)]
    [InlineData("98.31", 98)]
    [InlineData("79.44", 83)]
    [InlineData("79.43", 82)]
    [InlineData("71.17", 75)]
    [InlineData("71.18", 76)]
    [InlineData("70.00", 75)]
    [InlineData("69.99", 74)]
    [InlineData("65.34", 74)]
    [InlineData("65.33", 73)]
    [InlineData("4.68", 61)]
    [InlineData("4.67", 60)]
    [InlineData("0", 60)]
    public void The_table_of_2026_is_read_at_the_lowest_edge_of_each_row(string initial, int expected)
    {
        TermGradeResult result = FromInitial(decimal.Parse(initial, System.Globalization.CultureInfo.InvariantCulture), 2026);

        result.TermGrade.Should().Be(expected);
        result.Transmuted.Should().BeTrue();
        result.FloorUsed.Should().BeFalse();
    }

    [Fact]
    public void The_table_of_2026_has_every_grade_once_and_follows_its_formula_from_75_up()
    {
        IReadOnlyList<TransmutationRow> rows = TransmutationTable.For2026.Rows;

        rows.Should().HaveCount(41);
        rows.Select(row => row.Grade).Should().Equal(Enumerable.Range(60, 41).Reverse());
        rows.Select(row => row.LowestInitialGrade).Should().BeInDescendingOrder();
        rows.Where(row => row.Grade >= 75).Should().HaveCount(26).And.OnlyContain(row => row.LowestInitialGrade == 70m + (1.18m * (row.Grade - 75)));
    }

    [Fact]
    public void The_rows_of_2026_below_75_are_the_ones_the_source_has() =>
        TransmutationTable.For2026.Rows.Where(row => row.Grade < 75).Select(row => row.LowestInitialGrade).Should().Equal(
            65.34m, 60.67m, 56.01m, 51.34m, 46.67m, 42.01m, 37.34m, 32.68m, 28.01m, 23.35m, 18.68m, 14.01m, 9.35m, 4.68m, 0.00m);

    [Fact]
    public void The_initial_grade_of_2026_is_rounded_to_two_decimals_before_the_table()
    {
        FromInitial(69.995m, 2026).TermGrade.Should().Be(75);
        FromInitial(69.9946m, 2026).TermGrade.Should().Be(74, "it is 69.99, not 69.995 and then 70.00");
        FromInitial(69.995m, 2026, new(HalfRounding: HalfRounding.Down)).TermGrade.Should().Be(74);
    }

    [Theory]
    [InlineData(2027)]
    [InlineData(2028)]
    public void There_is_no_table_from_2027_on(int year)
    {
        FromInitial(70, year).TermGrade.Should().Be(70);
        FromInitial(70, year).Transmuted.Should().BeFalse();
    }

    [Theory]
    [InlineData(100, "Advancing", "Namumukod-tangi")]
    [InlineData(90, "Advancing", "Namumukod-tangi")]
    [InlineData(89, "Benchmarking", "Napamamalas")]
    [InlineData(80, "Benchmarking", "Napamamalas")]
    [InlineData(79, "Connecting", "Natutungo")]
    [InlineData(75, "Connecting", "Natutungo")]
    [InlineData(74, "Developing", "Napauunlad")]
    [InlineData(65, "Developing", "Napauunlad")]
    [InlineData(64, "Emerging", "Nagsisimula")]
    [InlineData(0, "Emerging", "Nagsisimula")]
    public void Every_whole_grade_has_one_descriptor(int grade, string english, string filipino)
    {
        DescriptorBand band = Policy().Numerical!.DescriptorOf(grade);

        band.English.Should().Be(english);
        band.Filipino.Should().Be(filipino);
    }

    [Fact]
    public void The_descriptors_follow_each_other_without_a_gap_or_an_overlap()
    {
        IReadOnlyList<DescriptorBand> bands = Policy().Numerical!.Descriptors.Value;

        bands.Should().HaveCount(5);
        bands.Select(band => band.Highest).Should().Equal([100, .. bands.Take(4).Select(band => band.Lowest - 1)]);
        bands[^1].Lowest.Should().Be(0);
    }

    [Fact]
    public void The_descriptor_is_looked_up_with_the_rounded_grade() => FromInitial(89.5m).Descriptor!.English.Should().Be("Advancing");

    [Fact]
    public void Percentages_are_checked_like_scores()
    {
        TermGrading.FromPercentages(Policy(), LearningAreaGroup.Academic, new(101, 80, 80)).State.Should().Be(AnswerState.Refused);
        TermGrading.FromPercentages(Policy(), LearningAreaGroup.Academic, new(null, 80, 80)).State.Should().Be(AnswerState.Held);
        TermGrading.FromPercentages(Policy(), LearningAreaGroup.Academic, new(80, 80, 80, TermExam: 80)).State.Should().Be(AnswerState.Refused);
        TermGrading.FromPercentages(Policy(), LearningAreaGroup.Academic, new(80, 80, FirstSummative: 100, SecondSummative: 0, TermExam: 50))
            .InitialGrade.Should().Be((ExactNumber)71);
        TermGrading.FromInitialGrade(Policy(), 100.1m).State.Should().Be(AnswerState.Refused);
    }

    [Fact]
    public void A_descriptive_grade_level_has_no_term_grade() =>
        TermGrading.FromInitialGrade(Policy(2), 80).State.Should().Be(AnswerState.Refused);
}
