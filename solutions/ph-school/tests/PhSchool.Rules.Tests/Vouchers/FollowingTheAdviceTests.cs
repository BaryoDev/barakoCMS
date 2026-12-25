using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>A school does what a finding says, one step at a time, and checks again after each step.</summary>
public class FollowingTheAdviceTests
{
    private static readonly DateOnly SentBackOn = new(2027, 12, 5);

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    public void A_bill_made_twice_is_cancelled_and_its_money_sent_back(int instalment, bool isOnAccounts)
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2027, 12, 10));
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2027, 10, 20), instalment);
        if (!isOnAccounts)
        {
            school.Payments.Clear();
        }

        Only(school, instalment == 1 ? VoucherCodes.BillRepeats : VoucherCodes.MaybeOneBillTwice);
        Centavos again = TwoCutOffSchool.PaidFor(school, TwoCutOffSchool.SecondBill);
        List<VoucherBillingLine> second = [.. school.Lines.Where(l => l.BillingId == TwoCutOffSchool.SecondBill)];
        HashSet<string> first = [.. school.Lines.Where(l => l.BillingId == TwoCutOffSchool.FirstBill).Select(l => l.Id)];

        CancelBill(school, TwoCutOffSchool.SecondBill);
        school.Summarise();

        VoucherFinding waits = Only(school, VoucherCodes.PaidLineCancelled);
        waits.Severity.Should().Be(FindingSeverity.Warning);
        waits.Records.Should().Contain(r => r.Id == TwoCutOffSchool.SecondBill);
        waits.Evidence.Should().Contain($"PHP {again}");
        waits.Action.Should().Contain($"Keep bill {TwoCutOffSchool.FirstBill}").And.Contain($"PHP {again}").And.NotContain("take it off the billing");
        first.Should().NotBeEmpty().And.OnlyContain(id => !waits.Message.Contains(id));

        // Half of them first. The rest still waits, and nobody who is settled is named.
        SendBack(school, second.Take(second.Count / 2));
        VoucherFinding rest = Only(school, VoucherCodes.PaidLineCancelled);
        rest.Action.Should().Contain($"PHP {new Centavos(second.Skip(second.Count / 2).Sum(l => l.Amount.Value))}");
        rest.Records.Should().NotContain(r => r.Id == second[0].LearnerId);

        SendBack(school, second.Skip(second.Count / 2));
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void Of_two_bills_sent_on_one_day_the_one_paid_later_asks_again()
    {
        TestSchool school = TestSchool.Clean();
        const string later = "bill-a-later";
        List<VoucherBillingLine> again = [.. school.Lines.Where(l => l.BillingId == TwoCutOffSchool.FirstBill).Select(l => l with { Id = l.Id + "-again", BillingId = later, ReceivedOn = TestSchool.PaidOn.AddDays(3) })];
        school.Lines.AddRange(again);
        school.Payments.AddRange(again.Select(l => new SubsidyPayment("payment-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, l.Amount, l.ReceivedOn!.Value)));
        school.Bills.Add(new BillingReceivable(later, TestSchool.Senior, TestSchool.PapersCompleteOn, TestSchool.PaidOn.AddDays(3), TestSchool.BilledOn));
        school.Summarise();

        Only(school, VoucherCodes.BillRepeats).Problem.Should().StartWith($"Bill {later} asks again for what bill {TwoCutOffSchool.FirstBill}");
    }

    [Fact]
    public void One_line_billed_and_paid_twice_names_the_line_to_keep()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.Pay(id);
        VoucherBillingLine right = school.Line(id);
        VoucherBillingLine again = right with { Id = "line-again", ReceivedOn = TestSchool.PaidOn.AddDays(3) };
        school.Lines.Add(again);
        school.Payments.Add(new SubsidyPayment("payment-again", id, TestSchool.Esc, TestSchool.Year, right.Amount, again.ReceivedOn!.Value));
        school.Summarise();
        Only(school, VoucherCodes.SameLearnerTwice);

        TestSchool.Edit(school.Lines, l => l.Id == again.Id, l => l with { Status = BillingLineStatus.Cancelled });
        school.Summarise();

        VoucherFinding waits = Only(school, VoucherCodes.PaidLineCancelled);
        waits.Severity.Should().Be(FindingSeverity.Warning);
        waits.Action.Should().Contain($"Keep line {right.Id}").And.Contain($"PHP {again.Amount}");

        SendBack(school, [again]);
        school.Problems().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(12)]
    public void The_second_half_is_posted_learner_by_learner(int posted)
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 25));
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 10), instalment: 2);
        List<SubsidyPayment> second = [.. school.Payments.Where(p => p.Id.StartsWith("second-", StringComparison.Ordinal))];
        second.Should().HaveCountGreaterThan(17);
        school.Payments.RemoveAll(p => second.Skip(posted).Contains(p));

        VoucherFinding finding = Only(school, VoucherCodes.PaymentDiffers);

        finding.Problem.Should().Contain(TwoCutOffSchool.SecondBill).And.Contain($"{second.Count - posted} ");
        finding.Message.Should().NotContain(TwoCutOffSchool.FirstBill).And.NotContain("-1 ");
        finding.Records.Should().NotContain(r => r.Kind == RecordKind.BillingLine && r.Id.EndsWith("-1"));
        finding.Action.Should().Contain("still being posted");

        school.Payments.AddRange(second.Skip(posted));
        school.Problems().Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void One_learner_whose_second_half_is_not_on_the_account_is_told_about_that_half(int centavos)
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 25));
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 10), instalment: 2);
        string id = school.PlainBilled(TestSchool.Senior)[0];
        VoucherBillingLine second = school.Lines.Single(l => l.LearnerId == id && l.Instalment == 2);
        if (centavos == 0)
        {
            TestSchool.Remove(school.Payments, p => p.Id == "second-" + second.Id);
        }
        else
        {
            TestSchool.Edit(school.Payments, p => p.Id == "second-" + second.Id, p => p with { Amount = p.Amount + new Centavos(centavos) });
        }

        VoucherFinding finding = Only(school, VoucherCodes.PaymentDiffers);

        finding.Records.Where(r => r.Kind == RecordKind.BillingLine).Select(r => r.Id).Should().Equal(second.Id);
        finding.Evidence.Should().Contain(second.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_child_on_two_records_each_billed_for_a_half_was_not_paid_twice(bool isSameName)
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 25));
        string kept = school.PlainBilled(TestSchool.Senior)[0];
        string other = PlantedMistakes.AddLookAlike(school, kept, l => isSameName ? l with { LastName = l.LastName.ToUpperInvariant() } : l with { LastName = l.LastName + "h" });
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 10), instalment: 2);
        TestSchool.Remove(school.Lines, l => l.LearnerId == kept && l.Instalment == 2);
        TestSchool.Remove(school.Lines, l => l.LearnerId == other && l.Instalment == 1);
        TestSchool.Remove(school.Payments, p => p.LearnerId == kept && p.Id.StartsWith("second-", StringComparison.Ordinal));
        TestSchool.Remove(school.Payments, p => p.LearnerId == other && !p.Id.StartsWith("second-", StringComparison.Ordinal));
        school.Summarise();
        string code = isSameName ? VoucherCodes.ProbableDuplicate : VoucherCodes.MaybeSameChild;

        VoucherFinding finding = school.Problems().Should().ContainSingle(f => f.Code == code).Subject;

        finding.Action.Should().StartWith("Compare the birth certificates").And.NotContain("twice").And.NotContain("Cancel")
            .And.Contain("move the line").And.Contain("payment");
        school.Problems().Should().NotContain(f => f.Severity == FindingSeverity.Error);

        school.EditLines(other, l => l with { LearnerId = kept, Lrn = school.Learner(kept).Lrn, CertificateNumber = school.Line(kept).CertificateNumber });
        NoError(school);
        school.EditPayments(other, p => p with { LearnerId = kept });
        NoError(school);
        TestSchool.Edit(school.Grants, g => g.LearnerId == other, g => g with { Status = GrantStatus.Ended, EndedOn = school.AsOf });
        NoError(school);
        school.ReverseCredit(other);
        school.Summarise();
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void Only_the_half_that_both_records_were_paid_for_was_paid_twice()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 25));
        string kept = school.PlainBilled(TestSchool.Senior)[0];
        string other = PlantedMistakes.AddLookAlike(school, kept, l => l with { LastName = l.LastName + "h" });
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 10), instalment: 2);
        Centavos first = school.Lines.Single(l => l.LearnerId == other && l.Instalment == 1).Amount;
        TestSchool.Remove(school.Lines, l => l.LearnerId == other && l.Instalment == 2);
        TestSchool.Remove(school.Payments, p => p.LearnerId == other && p.Id.StartsWith("second-", StringComparison.Ordinal));
        school.Summarise();

        school.Problems().Should().ContainSingle(f => f.Code == VoucherCodes.MaybeSameChild).Which.Action.Should().Contain($"paid PHP {first} twice");
    }

    [Fact]
    public void Of_three_parts_only_the_one_on_both_records_was_paid_twice()
    {
        TestSchool school = TestSchool.Clean();
        string kept = school.PlainBilled(TestSchool.Esc)[0];
        string other = PlantedMistakes.AddLookAlike(school, kept, l => l with { LastName = l.LastName + "h" });
        school.EditProgramme(TestSchool.Esc, p => p with { InstalmentsPerYear = PolicyValue<int>.Known(3, p.InstalmentsPerYear.Source) });
        Centavos part = Centavos.FromPesos(3_000m);
        foreach ((string id, int[] parts) in new[] { (kept, new[] { 1, 2 }), (other, new[] { 2, 3 }) })
        {
            VoucherBillingLine line = school.Line(id);
            school.Lines.Remove(line);
            school.Lines.AddRange(parts.Select(n => line with { Id = $"{line.Id}-{n}", Instalment = n, Amount = part, Status = BillingLineStatus.Paid, ReceivedAmount = part, ReceivedOn = TestSchool.PaidOn }));
        }

        school.Problems().Should().ContainSingle(f => f.Code == VoucherCodes.MaybeSameChild).Which.Action.Should().Contain($"paid PHP {part} twice");
    }

    [Fact]
    public void A_return_on_the_account_counts_against_what_the_cancelled_line_says_came()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Elementary)[0];
        school.Pay(id);
        school.Payments.RemoveAll(p => p.LearnerId == id);
        school.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
        Centavos came = school.Lines.Single(l => l.LearnerId == id).Amount;
        Centavos part = Centavos.FromPesos(3_000m);

        school.Payments.Add(new SubsidyPayment("back-1", id, TestSchool.Elementary, TestSchool.Year, -part, SentBackOn));
        school.Problems().Should().ContainSingle(f => f.Code == VoucherCodes.MoneyWithoutClaim).Which.Action.Should().Contain($"goes back: PHP {came - part}");

        school.Payments.Add(new SubsidyPayment("back-2", id, TestSchool.Elementary, TestSchool.Year, part - came, SentBackOn));
        school.Problems().Should().NotContain(f => f.Code == VoucherCodes.MoneyWithoutClaim || f.Code == VoucherCodes.SentBackTooMuch);
    }

    [Theory]
    [InlineData(TestSchool.Senior, true)]
    [InlineData(TestSchool.Senior, false)]
    [InlineData(TestSchool.Esc, true)]
    [InlineData(TestSchool.Esc, false)]
    public void A_whole_paid_bill_that_was_cancelled_is_one_finding_until_its_money_went_back(string programme, bool isAmountKept)
    {
        TestSchool school = TestSchool.Clean();
        string bill = programme == TestSchool.Senior ? TwoCutOffSchool.FirstBill : "bill-esc";
        if (programme == TestSchool.Esc)
        {
            TestSchool.Edit(school.Bills, b => b.BillingId == bill, b => b with { PaidOn = TestSchool.PaidOn });
            school.Lines.Where(l => l.BillingId == bill && l.Status == BillingLineStatus.Sent).Select(l => l.LearnerId).ToList().ForEach(school.Pay);
        }

        school.Problems().Should().BeEmpty();
        List<VoucherBillingLine> paid = [.. school.Lines.Where(l => l.BillingId == bill && l.Status == BillingLineStatus.Paid)];
        CancelBill(school, bill);
        if (!isAmountKept)
        {
            TestSchool.Edit(school.Lines, l => l.BillingId == bill, l => l with { ReceivedAmount = null, ReceivedOn = null });
        }

        school.Summarise();

        List<VoucherFinding> problems = school.Problems();
        problems.Should().NotContain(f => f.Severity == FindingSeverity.Error);
        VoucherFinding finding = problems.Should().ContainSingle(f => f.Records.Any(r => r.Id == bill) || f.Code == VoucherCodes.MoneyWithoutClaim, PlantedMistakeTests.Messages(problems)).Subject;
        finding.Code.Should().Be(VoucherCodes.PaidLineCancelled);
        finding.Evidence.Should().Contain($"PHP {new Centavos(paid.Sum(l => l.Amount.Value))}");
        problems.Should().HaveCount(1, PlantedMistakeTests.Messages(problems));

        SendBack(school, paid);
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Severity == FindingSeverity.Error || f.Code == VoucherCodes.PaidBillWithoutLines || f.Code == VoucherCodes.PaidLineCancelled || f.Code == VoucherCodes.MoneyWithoutClaim);
    }

    private static void CancelBill(TestSchool school, string bill) =>
        TestSchool.Edit(school.Lines, l => l.BillingId == bill, l => l with { Status = BillingLineStatus.Cancelled });

    private static void SendBack(TestSchool school, IEnumerable<VoucherBillingLine> lines) =>
        school.Payments.AddRange([.. lines.Select(l => new SubsidyPayment("back-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, -l.Amount, SentBackOn))]);

    private static void NoError(TestSchool school) => school.Problems().Should().NotContain(f => f.Severity == FindingSeverity.Error);

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems.Take(4)));
        return problems[0];
    }
}
