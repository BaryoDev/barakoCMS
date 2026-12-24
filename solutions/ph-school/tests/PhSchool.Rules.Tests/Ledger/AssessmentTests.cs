using FluentAssertions;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class AssessmentTests
{
    private static readonly AssessmentPolicy Policy = new(CentavoRounding.HalfUp, PercentageBase.FullAmount);

    private static readonly FeeSchedule Schedule = new(
        "fees-g7",
        Year,
        new GradeLevel(7),
        [
            new FeeLine("TUITION", "Tuition", new Centavos(2_500_005)),
            new FeeLine("MISC", "Miscellaneous", new Centavos(700_000)),
            new FeeLine("FREE", "Not charged this year", Centavos.Zero),
        ]);

    private static readonly Enrolment Enrolment =
        new("enr-1", "learner-a", Year, new GradeLevel(7), null, EnrolmentStatus.Applied, null, null);

    [Theory]
    [InlineData(CentavoRounding.HalfUp, 5, 50, 3)]
    [InlineData(CentavoRounding.HalfToEven, 5, 50, 2)]
    [InlineData(CentavoRounding.Down, 5, 50, 2)]
    [InlineData(CentavoRounding.Up, 5, 50, 3)]
    [InlineData(CentavoRounding.HalfToEven, 7, 50, 4)]
    [InlineData(CentavoRounding.HalfUp, 101, 1, 1)]
    [InlineData(CentavoRounding.Up, 101, 1, 2)]
    [InlineData(CentavoRounding.Down, 199, 1, 1)]
    public void A_fraction_of_a_centavo_follows_the_rounding_the_school_chose(CentavoRounding rounding, long amount, int percent, long expected)
    {
        Percentages.Of(new Centavos(amount), percent, rounding).Value.Should().Be(expected);
    }

    [Fact]
    public void A_percentage_applies_only_to_the_chosen_lines()
    {
        Assessment assessment = Assess(DiscountRule.Percentage("SIB", "Sibling", 10m, "TUITION"));

        assessment.Charges.Value.Should().Be(3_200_005);
        assessment.Discounts.Value.Should().Be(250_001, "half a centavo rounds up in this policy");
        assessment.Lines[1].Discounts.Should().BeEmpty();
        assessment.Net.Value.Should().Be(2_950_004);
    }

    [Fact]
    public void A_fixed_discount_fills_the_named_lines_in_order()
    {
        Assessment assessment = Assess(DiscountRule.Fixed("GRANT", "Grant", new Centavos(1_000_000), "MISC", "TUITION"));

        assessment.Lines[1].DiscountTotal.Value.Should().Be(700_000);
        assessment.Lines[0].DiscountTotal.Value.Should().Be(300_000);
    }

    [Fact]
    public void The_policy_says_what_a_second_percentage_is_taken_of()
    {
        DiscountRule[] discounts = [DiscountRule.Percentage("A", "A", 50m, "MISC"), DiscountRule.Percentage("B", "B", 10m, "MISC")];

        Assessments.Assess(Enrolment, Schedule, discounts, Policy).Value!.Discounts.Value.Should().Be(420_000);
        Assessments.Assess(Enrolment, Schedule, discounts, Policy with { PercentageBase = PercentageBase.AmountLeftAfterEarlierDiscounts })
            .Value!.Discounts.Value.Should().Be(385_000);
    }

    [Fact]
    public void Discounts_that_together_pass_the_fee_are_refused_not_trimmed()
    {
        Codes(DiscountRule.Percentage("A", "A", 60m, "MISC"), DiscountRule.Percentage("B", "B", 60m, "MISC"))
            .Should().Equal(LedgerCodes.DiscountTooLarge);
        Codes(DiscountRule.Fixed("C", "C", new Centavos(700_001), "MISC")).Should().Equal(LedgerCodes.DiscountTooLarge);
        Codes(DiscountRule.Fixed("C", "C", new Centavos(400_000), "MISC"), DiscountRule.Percentage("A", "A", 50m, "MISC"))
            .Should().Equal(LedgerCodes.DiscountTooLarge);
    }

    [Theory]
    [InlineData(CentavoRounding.HalfUp, 5_001, 5_000)]
    [InlineData(CentavoRounding.Up, 5_001, 5_000)]
    [InlineData(CentavoRounding.Down, 5_000, 5_001)]
    [InlineData(CentavoRounding.HalfToEven, 5_000, 5_001)]
    public void The_last_of_the_discounts_that_make_a_whole_takes_the_remainder(CentavoRounding rounding, long first, long last)
    {
        FeeSchedule schedule = Schedule with { Lines = [new FeeLine("MISC", "Miscellaneous", new Centavos(10_001))] };
        DiscountRule[] halves = [DiscountRule.Percentage("A", "A", 50m, "MISC"), DiscountRule.Percentage("B", "B", 50m, "MISC")];

        LedgerResult<Assessment> result = Assessments.Assess(Enrolment, schedule, halves, Policy with { Rounding = rounding });

        result.Problems.Should().BeEmpty();
        result.Value!.Lines[0].Discounts.Select(discount => discount.Amount.Value).Should().Equal(first, last);
        result.Value.Net.Should().Be(Centavos.Zero);
    }

    [Fact]
    public void Rounding_up_never_takes_more_than_the_fee_but_too_high_a_percentage_is_still_refused()
    {
        FeeSchedule schedule = Schedule with { Lines = [new FeeLine("MISC", "Miscellaneous", new Centavos(1))] };
        AssessmentPolicy up = Policy with { Rounding = CentavoRounding.Up };
        DiscountRule first = DiscountRule.Percentage("A", "A", 49m, "MISC");

        Assessments.Assess(Enrolment, schedule, [first, DiscountRule.Percentage("B", "B", 49m, "MISC")], up)
            .Value!.Net.Should().Be(Centavos.Zero);
        Assessments.Assess(Enrolment, schedule, [first, DiscountRule.Percentage("B", "B", 51.01m, "MISC")], up)
            .Problems.Should().ContainSingle().Which.Code.Should().Be(LedgerCodes.DiscountTooLarge);
    }

    [Fact]
    public void A_discount_that_makes_no_sense_is_refused()
    {
        Codes(DiscountRule.Percentage("A", "A", 0m, "MISC")).Should().Equal(LedgerCodes.DiscountInvalid);
        Codes(DiscountRule.Percentage("A", "A", 100.01m, "MISC")).Should().Equal(LedgerCodes.DiscountInvalid);
        Codes(DiscountRule.Fixed("A", "A", Centavos.Zero, "MISC")).Should().Equal(LedgerCodes.DiscountInvalid);
        Codes(DiscountRule.Percentage("A", "A", 5m)).Should().Equal(LedgerCodes.DiscountInvalid);
        Codes(DiscountRule.Percentage("A", "A", 5m, "MISC", "MISC")).Should().Equal(LedgerCodes.DiscountInvalid);
        Codes(DiscountRule.Percentage("A", "A", 5m, "BOOKS")).Should().Equal(LedgerCodes.DiscountLineUnknown);
        Codes(DiscountRule.Percentage("A", "A", 5m, "MISC"), DiscountRule.Percentage("A", "A", 5m, "TUITION"))
            .Should().Equal(LedgerCodes.DiscountDuplicate);
    }

    [Fact]
    public void A_schedule_for_another_grade_or_year_or_with_bad_lines_is_refused()
    {
        ScheduleCodes(Schedule with { GradeLevel = new GradeLevel(8) }).Should().Equal(LedgerCodes.FeeScheduleMismatch);
        ScheduleCodes(Schedule with { SchoolYear = new SchoolYear(2026) }).Should().Equal(LedgerCodes.FeeScheduleMismatch);
        ScheduleCodes(Schedule with { Lines = [new FeeLine("A", "A", new Centavos(-1))] }).Should().Equal(LedgerCodes.FeeLineInvalid);
        ScheduleCodes(Schedule with { Lines = [new FeeLine("A", "A", new Centavos(long.MaxValue)), new FeeLine("B", "B", new Centavos(1))] })
            .Should().Equal(LedgerCodes.AmountTooLarge);
        ScheduleCodes(Schedule with { Lines = [.. Schedule.Lines, Schedule.Lines[0]] }).Should().Equal(LedgerCodes.FeeLineDuplicate);
    }

    [Fact]
    public void The_posted_entries_are_a_valid_ledger_with_the_same_net()
    {
        Assessment assessment = Assess(
            DiscountRule.Percentage("SIB", "Sibling", 12.5m, "TUITION", "MISC"),
            DiscountRule.Fixed("EARLY", "Early", new Centavos(1), "MISC"));

        IReadOnlyList<LedgerEntry> entries = assessment.ToEntries("enr-1", Day(1));

        entries.Should().HaveCount(5, "a line with no amount posts nothing");
        LedgerCheck.Check(entries).Should().BeEmpty();
        Statements.Build(entries, "learner-a", Year, Day(1)).Value!.Closing.Family.Should().Be(assessment.Net);
        LedgerCheck.Check([.. entries, .. entries]).Should().Contain(problem => problem.Code == LedgerCodes.IdDuplicate);
    }

    private static Assessment Assess(params DiscountRule[] discounts) =>
        Assessments.Assess(Enrolment, Schedule, discounts, Policy).Value!;

    private static IEnumerable<string> Codes(params DiscountRule[] discounts)
    {
        LedgerResult<Assessment> result = Assessments.Assess(Enrolment, Schedule, discounts, Policy);
        result.Value.Should().BeNull();
        return result.Problems.Select(problem => problem.Code);
    }

    private static IEnumerable<string> ScheduleCodes(FeeSchedule schedule) =>
        Assessments.Assess(Enrolment, schedule, [], Policy).Problems.Select(problem => problem.Code);
}
