using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class ReceiptTests
{
    private static readonly Centavos Billed = Centavos.FromPesos(9_000.25m);

    [Fact]
    public void Money_paid_twice_is_named_to_the_centavo()
    {
        (TestSchool school, string id) = Paid();
        school.EditLines(id, l => l with { ReceivedAmount = Billed + Billed });

        VoucherFinding finding = Only(school, VoucherCodes.PaidTooMuch);

        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Evidence.Should().Contain("bill PHP 9,000.25").And.Contain("PHP 18,000.50 was received").And.Contain("PHP 9,000.25 too much");
        finding.Action.Should().Contain("the money goes back: PHP 9,000.25");
    }

    [Fact]
    public void Money_paid_short_is_named_to_the_centavo()
    {
        (TestSchool school, string id) = Paid();
        Centavos came = Centavos.FromPesos(8_999.99m);
        school.EditLines(id, l => l with { ReceivedAmount = came });
        school.EditPayments(id, p => p with { Amount = came });

        VoucherFinding finding = Only(school, VoucherCodes.PaidShort);

        finding.Evidence.Should().Contain("PHP 8,999.99").And.Contain("PHP 0.26 is missing");
        finding.Records.Should().Contain(r => r.Kind == RecordKind.SubsidyPayment);
    }

    [Fact]
    public void A_payment_that_was_voided_and_entered_again_is_one_payment_whatever_date_the_first_had()
    {
        (TestSchool school, string id) = Paid();
        SubsidyPayment right = school.Payments.Single(p => p.LearnerId == id);
        school.Payments.Add(right with { Id = "wrong", ReceivedOn = new DateOnly(2027, 1, 3) });
        school.Payments.Add(right with { Id = "void", Amount = -right.Amount, TakesBackId = "wrong" });

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_school_that_writes_payments_only_on_the_bill_is_told_once_and_not_warned()
    {
        TestSchool school = TestSchool.Clean();
        school.Payments.Clear();

        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords());

        findings.Where(f => f.Severity != FindingSeverity.Info).Should().BeEmpty();
        findings.Should().ContainSingle(f => f.Code == VoucherCodes.PaymentNotPosted);
        VoucherCheck.Run(school.ToRecords() with { SubsidyPayments = null })
            .Should().ContainSingle(f => f.Code == VoucherCodes.InputMissing && f.Problem.StartsWith("Payments"));
    }

    [Theory]
    [InlineData(EnrolmentStatus.Dropped, VoucherCodes.LeftEarly)]
    [InlineData(EnrolmentStatus.Cancelled, VoucherCodes.EnrolmentCancelled)]
    public void Money_already_received_for_a_learner_who_left_before_the_cut_off_goes_back(EnrolmentStatus how, string code)
    {
        (TestSchool school, string id) = Paid();
        Leave(school, id, how);

        Only(school, code).Action.Should().Contain("the money goes back: PHP 9,000.25 was already received");
    }

    [Fact]
    public void Money_that_was_already_returned_is_not_asked_back_again()
    {
        (TestSchool school, string id) = Paid();
        Leave(school, id, EnrolmentStatus.Dropped);
        school.Payments.Add(school.Payments.Single(p => p.LearnerId == id) with { Id = "returned", Amount = -Billed });

        Only(school, VoucherCodes.LeftEarly).Action.Should().NotContain("goes back");
    }

    [Fact]
    public void Money_for_a_line_that_was_cancelled_and_returned_is_settled()
    {
        (TestSchool school, string id) = Paid();
        Leave(school, id, EnrolmentStatus.Dropped);
        school.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
        school.Payments.Add(school.Payments.Single(p => p.LearnerId == id) with { Id = "returned", Amount = -Billed });
        TestSchool.Remove(school.Credits, c => c.LearnerId == id);
        school.Summarise();

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void Money_kept_for_a_cancelled_line_is_found_when_only_the_line_tells_of_it()
    {
        (TestSchool school, string id) = Paid();
        Leave(school, id, EnrolmentStatus.Dropped);
        school.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
        school.Payments.RemoveAll(p => p.LearnerId == id);
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.MoneyWithoutClaim);

        finding.Evidence.Should().Contain("PHP 9,000.25").And.Contain("before the billing cut-off of 2027-09-30");
        finding.Action.Should().Contain("the money goes back: PHP 9,000.25");
    }

    [Fact]
    public void Money_from_a_funder_the_school_never_bills_needs_a_grant_and_nothing_more()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainWithoutGrant()[0];
        Centavos aid = Centavos.FromPesos(2_000m);
        school.Grants.Add(new VoucherGrant("grant-city", id, "city-aid", TestSchool.Year, null, aid, GrantStatus.Active));
        school.Credits.Add(new SubsidyCredit("credit-city", id, "city-aid", TestSchool.Year, aid));
        school.Payments.Add(new SubsidyPayment("payment-city", id, "city-aid", TestSchool.Year, aid, TestSchool.PaidOn));

        school.Problems().Should().BeEmpty();

        TestSchool.Remove(school.Grants, g => g.Id == "grant-city");
        Only(school, VoucherCodes.MoneyWithoutClaim).Severity.Should().Be(FindingSeverity.Warning);
    }

    [Fact]
    public void One_mistake_on_a_whole_bill_is_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        foreach (string id in school.PlainBilled(TestSchool.Esc).Concat(school.Lines.Where(l => l.ProgrammeId == TestSchool.Esc && l.Status == BillingLineStatus.Sent).Select(l => l.LearnerId)).Distinct().ToList())
        {
            school.Pay(id);
            school.EditLines(id, l => l with { ReceivedAmount = l.Amount - new Centavos(1) });
            school.EditPayments(id, p => p with { Amount = p.Amount - new Centavos(1) });
        }

        int learners = school.Payments.Count(p => p.ProgrammeId == TestSchool.Esc);
        VoucherFinding finding = Only(school, VoucherCodes.PaidShort);

        learners.Should().BeGreaterThan(20);
        finding.Problem.Should().Contain($"all {learners} learners of bill bill-esc");
        finding.Evidence.Should().Contain($"Together that is PHP {new Centavos(learners)}");
    }

    [Fact]
    public void A_line_billed_twice_and_paid_twice_says_how_much_goes_back()
    {
        (TestSchool school, string id) = Paid();
        VoucherBillingLine line = school.Line(id);
        school.Lines.Add(line with { Id = "again" });
        Only(school, VoucherCodes.SameLearnerTwice).Action.Should().NotContain("goes back", "the account shows one payment");

        school.Payments.Add(school.Payments.Single(p => p.LearnerId == id) with { Id = "payment-again" });
        Only(school, VoucherCodes.SameLearnerTwice).Action.Should().Contain("goes back: PHP 9,000.25");
    }

    [Fact]
    public void A_wrong_day_on_the_bill_is_one_finding_and_not_one_for_each_line()
    {
        TestSchool school = TestSchool.Clean();
        DateOnly wrong = TestSchool.BilledOn.AddDays(-3);
        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-shs-voucher-1", b => b with { PaidOn = wrong });
        TestSchool.Edit(school.Lines, l => l.BillingId == "bill-shs-voucher-1", l => l with { ReceivedOn = wrong });
        TestSchool.Edit(school.Payments, _ => true, p => p with { ReceivedOn = wrong });

        Only(school, VoucherCodes.PaidBeforeBilled).Records.Should().ContainSingle(r => r.Id == "bill-shs-voucher-1");
    }

    [Fact]
    public void A_bill_with_no_day_written_on_it_is_not_judged_by_its_day()
    {
        TestSchool school = TestSchool.Clean();
        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-shs-voucher-1", b => b with { BilledOn = null });
        TestSchool.Edit(school.Payments, _ => true, p => p with { ReceivedOn = TestSchool.FirstDay });

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_bill_paid_late_is_noted_with_the_days_of_the_law()
    {
        TestSchool school = TestSchool.Clean();
        school.AsOf = new DateOnly(2028, 2, 1);
        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-shs-voucher-1", b => b with { PaidOn = TestSchool.PapersCompleteOn.AddDays(61) });

        VoucherFinding finding = VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.PaidLate).Subject;

        finding.Severity.Should().Be(FindingSeverity.Info);
        finding.Evidence.Should().Contain("1 day(s) after");
        finding.Rule.Should().Be(Ra12327.PaymentPeriod);

        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-shs-voucher-1", b => b with { PaidOn = TestSchool.PapersCompleteOn.AddDays(60) });
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.PaidLate);
    }

    [Fact]
    public void A_bill_that_is_still_a_draft_is_not_waited_for()
    {
        VoucherCheck.Run(TestSchool.Clean().ToRecords())
            .Where(f => f.Code == VoucherCodes.AwaitingPayment)
            .SelectMany(f => f.Records)
            .Select(r => r.Id)
            .Should().BeEquivalentTo("bill-esc", "bill-elementary-voucher");
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        VoucherFinding finding = school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(code);
        return finding;
    }

    private static void Leave(TestSchool school, string id, EnrolmentStatus how)
    {
        DateOnly on = new(2027, 8, 20);
        school.EditEnrolment(id, e => e with { Status = how, LeftOn = on });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month > on);
    }

    /// <summary>One learner whose whole year was billed and paid at PHP 9,000.25.</summary>
    private static (TestSchool School, string Learner) Paid()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.EditProgramme(TestSchool.Esc, p => p with { PublishedAmounts = PolicyValue<IReadOnlyList<PublishedAmount>>.Unknown("Not needed here.") });
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { Amount = Billed });
        TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = Billed });
        TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = Centavos.Zero });
        school.ChangeWithSummary(() => school.EditLines(id, l => l with { Amount = Billed }));
        school.Pay(id);
        return (school, id);
    }
}
