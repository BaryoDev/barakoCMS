using FluentAssertions;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using Xunit;
using static PhSchool.Rules.Tests.Ledger.LedgerSamples;

namespace PhSchool.Rules.Tests.Ledger;

public class LedgerCheckTests
{
    private static readonly LedgerEntry Charge = Entry("c1", LedgerEntryKind.Charge, 10_000, day: 5);

    [Fact]
    public void A_valid_ledger_has_no_problems()
    {
        LedgerCheck.Check([Charge, Entry("p1", LedgerEntryKind.Payment, 500, day: 6), VoidOf(Charge, "v1", 7)]).Should().BeEmpty();
    }

    [Fact]
    public void A_void_of_a_void_is_refused()
    {
        LedgerEntry first = VoidOf(Charge, "v1", 6);

        Codes([Charge, first], VoidOf(first, "v2", 7)).Should().Equal(LedgerCodes.VoidOfVoid);
    }

    [Fact]
    public void A_second_void_of_one_entry_is_refused()
    {
        Codes([Charge, VoidOf(Charge, "v1", 6)], VoidOf(Charge, "v2", 7)).Should().Equal(LedgerCodes.VoidTwice);
    }

    [Fact]
    public void A_void_of_an_entry_that_is_not_there_is_refused()
    {
        Codes([], VoidOf(Charge, "v1", 6)).Should().Equal(LedgerCodes.VoidTargetMissing);
    }

    [Fact]
    public void A_void_posted_ahead_of_its_entry_is_refused()
    {
        LedgerCheck.Check([VoidOf(Charge, "v1", 6), Charge]).Select(problem => problem.Code)
            .Should().Equal(LedgerCodes.VoidTargetMissing);
    }

    [Fact]
    public void A_void_must_have_a_reason_and_match_the_entry_it_cancels()
    {
        LedgerEntry good = VoidOf(Charge, "v1", 6);

        Codes([Charge], good).Should().BeEmpty();
        Codes([Charge], good with { Reason = " " }).Should().Equal(LedgerCodes.VoidReasonMissing);
        Codes([Charge], good with { Amount = new Centavos(9_999) }).Should().Equal(LedgerCodes.VoidAmountMismatch);
        Codes([Charge], good with { LearnerId = "learner-b" }).Should().Equal(LedgerCodes.VoidAccountMismatch);
        Codes([Charge], good with { SchoolYear = new SchoolYear(2026) }).Should().Equal(LedgerCodes.VoidAccountMismatch);
        Codes([Charge], good with { Date = Day(4) }).Should().Equal(LedgerCodes.VoidBeforeTarget);
        Codes([Charge], good with { VoidsEntryId = null }).Should().Equal(LedgerCodes.VoidTargetMissing);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void An_amount_that_is_not_above_zero_is_refused(long centavos)
    {
        Codes([], Charge with { Amount = new Centavos(centavos) }).Should().Equal(LedgerCodes.AmountNotPositive);
    }

    [Fact]
    public void An_entry_must_be_complete_and_its_id_new()
    {
        Codes([], Charge with { Id = "" }).Should().Equal(LedgerCodes.IdMissing);
        Codes([], Charge with { LearnerId = "" }).Should().Equal(LedgerCodes.LearnerMissing);
        Codes([], Charge with { Reference = " " }).Should().Equal(LedgerCodes.ReferenceMissing);
        Codes([], Charge with { Kind = (LedgerEntryKind)99 }).Should().Equal(LedgerCodes.KindUnknown);
        Codes([], Charge with { VoidsEntryId = "x" }).Should().Equal(LedgerCodes.VoidTargetNotAllowed);
        Codes([Charge], Charge with { Reference = "other" }).Should().Equal(LedgerCodes.IdDuplicate);
    }

    [Fact]
    public void A_subsidy_code_is_required_on_a_subsidy_credit_and_refused_on_a_charge()
    {
        Codes([], Entry("s1", LedgerEntryKind.SubsidyCredit, 1)).Should().Equal(LedgerCodes.SubsidyCodeMissing);
        Codes([], Charge with { SubsidyCode = "ESC" }).Should().Equal(LedgerCodes.SubsidyCodeNotAllowed);
        Codes([], Entry("p1", LedgerEntryKind.Payment, 1, subsidy: " ")).Should().Equal(LedgerCodes.SubsidyCodeMissing);
    }

    [Fact]
    public void One_reference_on_two_payments_is_flagged_but_does_not_block()
    {
        LedgerEntry first = Entry("p1", LedgerEntryKind.Payment, 100, reference: "OR-7");
        LedgerEntry second = Entry("p2", LedgerEntryKind.Payment, 200, learner: "learner-b", reference: " or-7");

        LedgerProblem flag = LedgerCheck.CheckAppend([first], second).Should().ContainSingle().Subject;

        flag.Should().Match<LedgerProblem>(problem => problem.Code == LedgerCodes.ReferenceDuplicate && !problem.Blocks && problem.EntryId == "p2");
        Codes([first], second with { Kind = LedgerEntryKind.Refund }).Should().BeEmpty("a refund is another kind");
    }

    [Fact]
    public void A_voided_payment_frees_its_reference_for_the_right_one()
    {
        LedgerEntry wrong = Entry("p1", LedgerEntryKind.Payment, 100, reference: "OR-7");
        LedgerEntry voided = VoidOf(wrong, "v1", 2);
        LedgerEntry right = Entry("p2", LedgerEntryKind.Payment, 1_000, day: 2, reference: "OR-7");

        Codes([wrong, voided], right).Should().BeEmpty();
        LedgerCheck.Check([wrong, voided, right]).Should().BeEmpty();
        LedgerCheck.Check([wrong, right, voided]).Should().BeEmpty("the void settled it");
        Codes([wrong, voided, right], right with { Id = "p3" }).Should().Equal(LedgerCodes.ReferenceDuplicate);
    }

    [Fact]
    public void Amounts_that_cannot_be_added_up_are_refused_by_the_check()
    {
        LedgerEntry first = Entry("c1", LedgerEntryKind.Charge, long.MaxValue - 1);
        LedgerEntry second = Entry("c2", LedgerEntryKind.Charge, long.MaxValue - 1);

        LedgerCheck.Check([first, second]).Select(problem => problem.Code).Should().Contain(LedgerCodes.AmountTooLarge);
        Statements.Build([first, second], "learner-a", Year, Day(9)).Value.Should().BeNull();
    }

    [Fact]
    public void One_subsidy_remittance_for_many_learners_has_its_own_flag()
    {
        LedgerEntry first = Entry("p1", LedgerEntryKind.Payment, 100, subsidy: "ESC", reference: "R-1");
        LedgerEntry second = Entry("p2", LedgerEntryKind.Payment, 100, learner: "learner-b", subsidy: "ESC", reference: "R-1");
        LedgerEntry again = second with { Id = "p3" };

        Codes([first], second).Should().Equal(LedgerCodes.ReferenceSharedBySubsidy);
        Codes([first, second], again).Should().Equal(LedgerCodes.ReferenceDuplicate);
    }

    [Fact]
    public void A_message_never_repeats_what_the_entry_holds()
    {
        LedgerEntry entry = Entry("v1", LedgerEntryKind.Void, -5, learner: "SECRET-LEARNER", reference: "SECRET-REF") with
        {
            Description = "SECRET-TEXT",
            VoidsEntryId = "SECRET-TARGET",
        };

        IReadOnlyList<LedgerProblem> problems = LedgerCheck.Check([entry]);

        problems.Should().HaveCount(3);
        problems.Should().OnlyContain(problem => !problem.Message.Contains("SECRET"));
    }

    private static IEnumerable<string> Codes(IReadOnlyList<LedgerEntry> existing, LedgerEntry candidate) =>
        LedgerCheck.CheckAppend(existing, candidate).Select(problem => problem.Code);
}
