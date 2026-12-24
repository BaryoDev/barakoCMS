using FluentAssertions;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class StatementOfAccountTests
{
    [Fact]
    public void Every_line_shows_the_balance_after_it_and_a_void_shows_both_lines()
    {
        LedgerEntry wrong = Entry("p1", LedgerEntryKind.Payment, 4_000, day: 3);
        StatementOfAccount statement = Build(
            [Entry("c1", LedgerEntryKind.Charge, 10_000), wrong, VoidOf(wrong, "v1", 5), Entry("p2", LedgerEntryKind.Payment, 400, day: 4)], asOf: 9);

        statement.Lines.Select(line => (line.Entry.Id, line.Balance.Family.Value, line.IsVoided)).Should().Equal(
            ("c1", 10_000, false), ("p1", 6_000, true), ("p2", 5_600, false), ("v1", 9_600, false));
        statement.Closing.Family.Value.Should().Be(9_600);
        statement.Totals.FamilyPayments.Value.Should().Be(400);
    }

    [Fact]
    public void A_void_dated_after_the_statement_does_not_count_yet()
    {
        LedgerEntry charge = Entry("c1", LedgerEntryKind.Charge, 10_000);
        LedgerEntry[] entries = [charge, VoidOf(charge, "v1", 20)];

        Build(entries, asOf: 19).Closing.Family.Value.Should().Be(10_000);
        Build(entries, asOf: 19).Lines.Should().ContainSingle().Which.IsVoided.Should().BeFalse();
        Build(entries, asOf: 20).Closing.Family.Value.Should().Be(0);
    }

    [Fact]
    public void A_subsidy_credit_moves_the_debt_from_the_family_to_the_program()
    {
        StatementOfAccount statement = Build(
            [
                Entry("c1", LedgerEntryKind.Charge, 30_000),
                Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, day: 2, subsidy: "ESC"),
                Entry("s2", LedgerEntryKind.SubsidyCredit, 1_000, day: 2, subsidy: "CITY"),
                Entry("p1", LedgerEntryKind.Payment, 4_000, day: 3, subsidy: "esc"),
                Entry("r1", LedgerEntryKind.Refund, 500, day: 4, subsidy: "ESC"),
            ],
            asOf: 9);

        statement.Closing.Should().Be(new AccountBalance(new Centavos(20_000), new Centavos(6_500)));
        statement.Subsidies.Select(program => (program.Code, program.Owes.Value)).Should().Equal(("CITY", 1_000), ("ESC", 5_500));
        statement.Totals.FamilyPayments.Should().Be(Centavos.Zero);
    }

    [Fact]
    public void An_instalment_is_overdue_the_day_after_its_due_date()
    {
        InstalmentPlan plan = Plan(9_000, 10, 40, 70);
        LedgerEntry[] entries = [Entry("c1", LedgerEntryKind.Charge, 9_000), Entry("p1", LedgerEntryKind.Payment, 1_000, day: 2)];

        StatementOfAccount onTheDay = Build(entries, asOf: 10, plan);
        StatementOfAccount dayAfter = Build(entries, asOf: 11, plan);

        onTheDay.Overdue.Should().Be(Centavos.Zero);
        onTheDay.NextDue.Should().Be(new NextDue(Day(10), new Centavos(2_000)));
        dayAfter.Overdue.Value.Should().Be(2_000);
        dayAfter.NextDue.Should().Be(new NextDue(Day(40), new Centavos(3_000)));
        dayAfter.DifferenceFromPlan.Should().Be(Centavos.Zero);
    }

    [Fact]
    public void An_overpayment_shows_as_credit_and_a_negative_balance()
    {
        StatementOfAccount statement = Build(
            [Entry("c1", LedgerEntryKind.Charge, 9_000), Entry("p1", LedgerEntryKind.Payment, 9_500, day: 2)], asOf: 100, Plan(9_000, 10, 40));

        statement.FamilyCredit.Value.Should().Be(500);
        statement.Closing.Family.Value.Should().Be(-500);
        statement.Overdue.Should().Be(Centavos.Zero);
        statement.NextDue.Should().BeNull();
    }

    [Fact]
    public void Charges_that_the_plan_does_not_cover_are_still_due()
    {
        StatementOfAccount statement = Build(
            [Entry("c1", LedgerEntryKind.Charge, 9_000), Entry("c2", LedgerEntryKind.Charge, 700, day: 5)], asOf: 6, Plan(9_000, 10, 40));

        statement.DifferenceFromPlan!.Value.Value.Should().Be(700);
        statement.Overdue.Value.Should().Be(700);
        statement.NextDue!.Amount.Value.Should().Be(4_500);
        statement.Dues.Single(due => due.Due.Amount.Value == 700).Due.DueDate.Should().Be(Day(5), "that is when the last charge was posted");
    }

    [Fact]
    public void A_family_that_paid_on_time_is_not_overdue_because_a_subsidy_was_withdrawn()
    {
        LedgerEntry subsidy = Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, subsidy: "ESC");
        LedgerEntry[] entries =
        [
            Entry("c1", LedgerEntryKind.Charge, 30_000), subsidy, Entry("p1", LedgerEntryKind.Payment, 21_000, day: 1), VoidOf(subsidy, "v1", 150),
        ];

        foreach (InstalmentPlan? plan in (InstalmentPlan?[])[null, Plan(21_000, 1, 30), Plan(30_000, 1, 30)])
        {
            StatementOfAccount statement = Statements.Build(entries, "learner-a", Year, Day(200), plan).Value!;

            statement.Closing.Family.Value.Should().Be(9_000);
            statement.Overdue.Should().Be(Centavos.Zero);
            statement.NextDue.Should().BeNull();
            statement.DueDateNotDecided.Should().Be(new UndecidedDue(new Centavos(9_000)));
        }

        Statements.Build(entries, "learner-a", Year, Day(200), Plan(21_000, 1, 30)).Value!.Dues
            .Should().HaveCount(2, "the plan already covers every charge");
        Statements.Build(entries, "learner-a", Year, Day(149)).Value!.DueDateNotDecided.Should().BeNull();
        Statements.Build(entries, "learner-a", Year, Day(200)).Problems.Should().ContainSingle()
            .Which.Should().Match<LedgerProblem>(problem => problem.Code == LedgerCodes.RestoredDueDateNotDecided && !problem.Blocks);
    }

    [Fact]
    public void The_school_policy_dates_the_amount_a_withdrawn_subsidy_puts_back()
    {
        LedgerEntry subsidy = Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, subsidy: "ESC");
        LedgerEntry[] entries = [Entry("c1", LedgerEntryKind.Charge, 30_000), subsidy, Entry("p1", LedgerEntryKind.Payment, 21_000), VoidOf(subsidy, "v1", 150)];

        NextDue? Next(RestoredSubsidyPolicy policy) => Statements.Build(entries, "learner-a", Year, Day(150), null, policy).Value!.NextDue;

        Next(RestoredSubsidyPolicy.DaysAfter(30)).Should().Be(new NextDue(Day(180), new Centavos(9_000)));
        Next(RestoredSubsidyPolicy.OnDate(Day(200))).Should().Be(new NextDue(Day(200), new Centavos(9_000)));
        Next(RestoredSubsidyPolicy.OnDate(Day(10))).Should().Be(new NextDue(Day(150), new Centavos(9_000)), "it is never back-dated");

        LedgerResult<StatementOfAccount> late = Statements.Build(entries, "learner-a", Year, Day(181), null, RestoredSubsidyPolicy.DaysAfter(30));
        late.Problems.Should().BeEmpty();
        late.Value!.Overdue.Value.Should().Be(9_000);
        late.Value.DueDateNotDecided.Should().BeNull();
    }

    [Fact]
    public void Only_the_part_of_a_subsidy_that_is_not_credited_again_is_restored()
    {
        LedgerEntry charge = Entry("c1", LedgerEntryKind.Charge, 30_000);
        LedgerEntry subsidy = Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, subsidy: "ESC");
        LedgerEntry[] withdrawn = [charge, subsidy, Entry("p1", LedgerEntryKind.Payment, 21_000), VoidOf(subsidy, "v1", 150)];

        UndecidedDue? Undecided(params LedgerEntry[] more) =>
            Statements.Build([.. withdrawn, .. more], "learner-a", Year, Day(200)).Value!.DueDateNotDecided;

        Undecided(Entry("s2", LedgerEntryKind.SubsidyCredit, 8_000, day: 160, subsidy: "ESC"))!.Remaining.Value.Should().Be(1_000);
        Undecided(Entry("s2", LedgerEntryKind.SubsidyCredit, 9_000, day: 150, subsidy: "CITY")).Should().BeNull();
        Undecided(Entry("p2", LedgerEntryKind.Payment, 4_000, day: 160))!.Remaining.Value.Should().Be(5_000);
        Undecided(VoidOf(charge, "v2", 160)).Should().BeNull("nothing is charged any more");
        Statements.Build([.. withdrawn, VoidOf(charge, "v2", 160)], "learner-a", Year, Day(200), null, RestoredSubsidyPolicy.DaysAfter(1))
            .Value!.Dues.Should().BeEmpty();
    }

    [Fact]
    public void A_subsidy_credited_again_pays_back_its_own_gap_and_not_a_late_instalment()
    {
        LedgerEntry subsidy = Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, subsidy: "ESC");
        LedgerEntry[] entries =
        [
            Entry("c1", LedgerEntryKind.Charge, 30_000), subsidy, Entry("p1", LedgerEntryKind.Payment, 16_000), VoidOf(subsidy, "v1", 150),
            Entry("s2", LedgerEntryKind.SubsidyCredit, 8_000, day: 160, subsidy: "ESC"),
        ];

        StatementOfAccount statement = Statements.Build(entries, "learner-a", Year, Day(200)).Value!;

        statement.Overdue.Value.Should().Be(5_000);
        statement.DueDateNotDecided!.Remaining.Value.Should().Be(1_000);
    }

    [Fact]
    public void A_refund_that_came_from_a_subsidy_is_not_back_dated_when_the_subsidy_goes()
    {
        LedgerEntry subsidy = Entry("s1", LedgerEntryKind.SubsidyCredit, 9_000, subsidy: "ESC");
        LedgerEntry[] entries =
        [
            Entry("c1", LedgerEntryKind.Charge, 5_000), subsidy, Entry("r1", LedgerEntryKind.Refund, 4_000, day: 20), VoidOf(subsidy, "v1", 150),
        ];

        StatementOfAccount statement = Statements.Build(entries, "learner-a", Year, Day(200)).Value!;

        statement.Overdue.Should().Be(Centavos.Zero);
        statement.DueDateNotDecided.Should().Be(new UndecidedDue(new Centavos(9_000)));
    }

    [Fact]
    public void A_plan_the_system_cannot_add_up_is_refused()
    {
        LedgerEntry[] entries = [Entry("c1", LedgerEntryKind.Charge, 10)];

        foreach (long amount in (long[])[-1, long.MaxValue])
        {
            LedgerResult<StatementOfAccount> result = Statements.Build(
                entries, "learner-a", Year, Day(2), new InstalmentPlan([new Instalment(1, Day(1), new Centavos(amount))]));

            result.Value.Should().BeNull();
            result.Problems.Should().ContainSingle().Which.Code.Should().Be(LedgerCodes.PlanInvalid);
        }
    }

    [Fact]
    public void A_refund_above_the_credit_is_owed_again()
    {
        StatementOfAccount statement = Build(
            [Entry("p1", LedgerEntryKind.Payment, 1_000), Entry("r1", LedgerEntryKind.Refund, 1_200, day: 5)], asOf: 6);

        statement.Closing.Family.Value.Should().Be(200);
        statement.Overdue.Value.Should().Be(200);
    }

    [Fact]
    public void An_earlier_school_year_is_shown_apart()
    {
        LedgerEntry old = Entry("c0", LedgerEntryKind.Charge, 333) with { SchoolYear = new SchoolYear(2026) };
        LedgerEntry later = Entry("c2", LedgerEntryKind.Charge, 55) with { SchoolYear = new SchoolYear(2028) };

        StatementOfAccount statement = Build([old, Entry("c1", LedgerEntryKind.Charge, 1_000), later], asOf: 9);

        statement.EarlierYears.Family.Value.Should().Be(333);
        statement.Closing.Family.Value.Should().Be(1_000);
    }

    [Fact]
    public void A_broken_ledger_gives_no_statement_and_another_learners_mistake_does_not_matter()
    {
        LedgerEntry charge = Entry("c1", LedgerEntryKind.Charge, 1_000);
        LedgerEntry stray = VoidOf(Entry("gone", LedgerEntryKind.Charge, 5), "v1", 2);

        LedgerResult<StatementOfAccount> broken = Statements.Build([charge, stray], "learner-a", Year, Day(9));

        broken.Value.Should().BeNull();
        broken.Problems.Should().ContainSingle().Which.Code.Should().Be(LedgerCodes.VoidTargetMissing);
        Statements.Build([charge, stray with { LearnerId = "learner-b" }], "learner-a", Year, Day(9)).Value.Should().NotBeNull();
    }

    private static StatementOfAccount Build(LedgerEntry[] entries, int asOf, InstalmentPlan? plan = null)
    {
        LedgerResult<StatementOfAccount> result = Statements.Build(entries, "learner-a", Year, Day(asOf), plan);
        result.Problems.Should().BeEmpty();
        return result.Value!;
    }

    private static InstalmentPlan Plan(long total, params int[] days) =>
        InstalmentPlan.Split(new Centavos(total), [.. days.Select(Day)], RemainderPlacement.LastInstalment);
}
