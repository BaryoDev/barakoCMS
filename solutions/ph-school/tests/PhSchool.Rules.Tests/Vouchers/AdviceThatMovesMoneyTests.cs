using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>A typing mistake must never end in money sent the wrong way, so the first step is always to look.</summary>
public class AdviceThatMovesMoneyTests
{
    private const string SecondBill = "bill-shs-voucher-2";

    private static readonly string[] AlreadyAboutInstalments =
        [VoucherCodes.BillRepeats, VoucherCodes.SameLearnerTwice, VoucherCodes.InstalmentWrong, VoucherCodes.InstalmentNotBilled, VoucherCodes.SummaryDiffers];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_second_bill_typed_as_the_first_instalment_is_one_finding_and_moves_no_money(bool isPaid)
    {
        TestSchool school = TestSchool.Clean();
        if (isPaid)
        {
            PayTheSecondBill(school);
        }

        int learners = TypeTheFirstInstalment(school);

        VoucherFinding finding = Only(school, VoucherCodes.BillRepeats);

        learners.Should().BeGreaterThan(20);
        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Records.Should().Contain(r => r.Id == SecondBill).And.Contain(r => r.Id == "bill-shs-voucher-1");
        finding.Evidence.Should().Contain($"{learners} learners").And.Contain("no more than the grant");
        finding.Action.Should().StartWith("Look at the instalment number").And.NotContain("goes back");
    }

    [Fact]
    public void What_else_is_wrong_is_still_found_beside_a_bill_with_the_wrong_instalment()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            Random random = new(seed);
            TestSchool school = TestSchool.Clean();
            List<PlantedMistake> planted = [.. PlantedMistakes.All.Where(m => !AlreadyAboutInstalments.Contains(m.Code)).OrderBy(_ => random.Next()).DistinctBy(m => m.Code).Take(5)];
            planted.ForEach(m => m.Plant(school, random));
            TypeTheFirstInstalment(school);

            school.Problems().Select(f => f.Code).Should().BeEquivalentTo(
                planted.Select(m => m.Code).Append(VoucherCodes.BillRepeats), "seed {0}: {1}", seed, PlantedMistakeTests.Messages(school.Problems()));
        }
    }

    [Fact]
    public void A_wrong_instalment_on_a_whole_bill_is_seen_when_nobody_knows_how_many_there_are()
    {
        TestSchool school = TestSchool.Clean();
        school.EditProgramme(TestSchool.Senior, p => p with { InstalmentsPerYear = PolicyValue<int>.Unknown("Not read.") });
        TypeTheFirstInstalment(school);

        Only(school, VoucherCodes.BillRepeats).Action.Should().StartWith("Look at the instalment number");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_whole_bill_made_twice_is_one_finding_that_says_the_two_are_more_than_the_grants(bool isPaid)
    {
        TestSchool school = TestSchool.Clean();
        List<VoucherBillingLine> again = [.. school.Lines.Where(l => l.BillingId == "bill-esc" && l.Status == BillingLineStatus.Sent)];
        if (isPaid)
        {
            again.ForEach(l => school.Pay(l.LearnerId));
            again = [.. again.Select(l => school.Lines.Single(x => x.Id == l.Id))];
            school.Payments.AddRange([.. again.Select(l => new SubsidyPayment("payment-again-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, l.Amount, TestSchool.PaidOn))]);
        }

        school.Lines.AddRange(again.Select(l => l with { Id = l.Id + "-again", BillingId = "bill-esc-again" }));
        school.Bills.Add(new BillingReceivable("bill-esc-again", TestSchool.Esc, TestSchool.PapersCompleteOn, null, TestSchool.BilledOn.AddDays(3)));
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.BillRepeats);

        again.Should().HaveCountGreaterThan(20);
        finding.Evidence.Should().Contain("more than the grant");
        finding.Action.Should().StartWith("Look at");
    }

    [Fact]
    public void One_learner_billed_twice_is_first_a_question_about_the_instalment_number()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Senior)[0];
        school.Pay(id);
        TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.Instalment == 2, l => l with { Instalment = 1 });

        string action = Only(school, VoucherCodes.SameLearnerTwice).Action;

        action.Should().StartWith("Look at the instalment number");
        action.IndexOf("instalment number").Should().BeLessThan(action.IndexOf("goes back"));
        action.Should().Contain("If the lines really bill the same part");
    }

    [Fact]
    public void Programme_money_posted_as_a_family_payment_is_not_given_back_to_the_family()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.Pay(school.PlainBilled(TestSchool.Esc)[1]);
        Centavos came = PostAsTheFamilys(school, id);

        VoucherFinding finding = Only(school, VoucherCodes.AboveCharges);

        finding.Evidence.Should().Contain($"PHP {came}").And.Contain("probably posted as a payment of the family");
        finding.Action.Should().StartWith("Look at").And.Contain("Nothing goes back to the family").And.NotContain("Return");
    }

    [Fact]
    public void Programme_money_posted_as_family_payments_for_many_learners_is_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Esc).Take(7)];
        ids.ForEach(id => PostAsTheFamilys(school, id));

        VoucherFinding finding = Only(school, VoucherCodes.AboveCharges);

        finding.Problem.Should().Contain("7 learners");
        finding.Records.Select(r => r.Id).Should().Contain(ids);
    }

    [Fact]
    public void Programme_money_missing_on_the_account_of_a_family_that_still_owes_is_looked_for_under_the_family()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.Pay(school.PlainBilled(TestSchool.Esc)[1]);
        TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = Centavos.Zero });
        school.Pay(id);
        TestSchool.Remove(school.Payments, p => p.LearnerId == id);

        Only(school, VoucherCodes.PaymentDiffers).Action.Should().Contain("as a payment of the family");
    }

    [Fact]
    public void A_family_that_really_paid_too_much_is_paid_back_only_after_a_look_at_the_entries()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = c.Tuition + c.OtherFees });

        string action = Only(school, VoucherCodes.AboveCharges).Action;

        action.Should().StartWith("Look at the payments and the charges first").And.Contain("If the family really paid too much");
    }

    [Fact]
    public void Every_advice_that_moves_money_or_takes_back_a_claim_begins_with_a_look()
    {
        Regex moves = new("goes back|[Rr]eturn |give .*back|[Cc]ancel (the|it|that)|off the b|take .* off|[Rr]everse|end the (grant|other)");
        Regex looks = new("^(Look|Check|Compare|Find|Ask|If the learner|Make sure)");
        HashSet<string> advice = [];
        foreach (PlantedMistake mistake in PlantedMistakes.All)
        {
            TestSchool school = TestSchool.Clean();
            mistake.Plant(school, new Random(3));
            advice.UnionWith(school.Problems().Select(f => f.Action).Where(a => moves.IsMatch(a)));
        }

        advice.Should().HaveCountGreaterThan(20);
        advice.Where(a => !looks.IsMatch(a)).Should().BeEmpty();
    }

    /// <summary>The programme paid, and the cashier entered it as money of a family that had already paid its part.</summary>
    private static Centavos PostAsTheFamilys(TestSchool school, string id)
    {
        school.Pay(id);
        Centavos came = school.Payments.Single(p => p.LearnerId == id).Amount;
        TestSchool.Remove(school.Payments, p => p.LearnerId == id);
        TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = c.Tuition + c.OtherFees - c.Discounts });
        return came;
    }

    private static int TypeTheFirstInstalment(TestSchool school)
    {
        TestSchool.Edit(school.Lines, l => l.BillingId == SecondBill, l => l with { Instalment = 1 });
        return school.Lines.Count(l => l.BillingId == SecondBill);
    }

    private static void PayTheSecondBill(TestSchool school)
    {
        TestSchool.Edit(school.Lines, l => l.BillingId == SecondBill, l => l with { Status = BillingLineStatus.Paid, ReceivedAmount = l.Amount, ReceivedOn = TestSchool.PaidOn });
        school.Payments.AddRange([.. school.Lines.Where(l => l.BillingId == SecondBill).Select(l => new SubsidyPayment("second-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, l.Amount, TestSchool.PaidOn))]);
        TestSchool.Edit(school.Bills, b => b.BillingId == SecondBill, b => b with { BilledOn = TestSchool.BilledOn, DocumentsCompleteOn = TestSchool.PapersCompleteOn, PaidOn = TestSchool.PaidOn });
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems).Replace("{", "(").Replace("}", ")"));
        return problems[0];
    }
}
