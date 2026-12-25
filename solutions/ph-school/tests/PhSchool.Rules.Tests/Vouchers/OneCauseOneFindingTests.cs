using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>One slip that touches many learners is one thing to put right.</summary>
public class OneCauseOneFindingTests
{
    private static readonly Centavos Fifty = Centavos.FromPesos(50m);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_whole_bill_off_by_the_same_amount_is_one_finding(bool isTooMuch)
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = SentUnder(school, TestSchool.Esc);
        TestSchool.Edit(school.Lines, l => l.BillingId == "bill-esc" && l.Status == BillingLineStatus.Sent, l => l with { Amount = isTooMuch ? l.Amount + Fifty : l.Amount - Fifty });
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.AmountDiffers);

        ids.Should().HaveCountGreaterThan(20);
        finding.Severity.Should().Be(isTooMuch ? FindingSeverity.Error : FindingSeverity.Warning);
        finding.Problem.Should().Contain($"{ids.Count} learners").And.Contain("bill-esc");
        finding.Evidence.Should().Contain("PHP 50.00").And.Contain($"PHP {new Centavos(Fifty.Value * ids.Count)}");
        finding.Records.Select(r => r.Id).Should().Contain(ids);
    }

    [Fact]
    public void A_credit_off_by_the_same_amount_for_many_learners_is_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Esc).Take(12)];
        TestSchool.Edit(school.Credits, c => ids.Contains(c.LearnerId), c => c with { Amount = c.Amount - Fifty });

        Only(school, VoucherCodes.CreditDiffers).Problem.Should().Contain("12 learners");
    }

    [Fact]
    public void Grants_of_one_grade_with_the_same_amount_that_is_on_no_list_are_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        GradeLevel grade = new(8);
        List<string> ids = [.. SentUnder(school, TestSchool.Esc).Where(id => school.GradeOf(id) == grade)];
        TestSchool.Edit(school.Grants, g => ids.Contains(g.LearnerId), g => g with { Amount = g.Amount - Fifty });
        TestSchool.Edit(school.Lines, l => ids.Contains(l.LearnerId), l => l with { Amount = l.Amount - Fifty });
        TestSchool.Edit(school.Credits, l => ids.Contains(l.LearnerId), l => l with { Amount = l.Amount - Fifty });
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.AmountNotPublished);

        ids.Should().HaveCountGreaterThan(5);
        finding.Problem.Should().Contain($"{ids.Count} grants");
    }

    [Fact]
    public void A_few_learners_paid_short_by_the_same_amount_are_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Senior).Take(3)];
        TestSchool.Edit(school.Lines, l => ids.Contains(l.LearnerId) && l.Status == BillingLineStatus.Paid, l => l with { ReceivedAmount = l.Amount - Fifty });
        TestSchool.Edit(school.Payments, p => ids.Contains(p.LearnerId), p => p with { Amount = p.Amount - Fifty });

        VoucherFinding finding = Only(school, VoucherCodes.PaidShort);

        finding.Problem.Should().Contain("3 learners").And.Contain("same amount");
        finding.Evidence.Should().Contain("PHP 50.00").And.Contain("PHP 150.00");
        finding.Records.Select(r => r.Id).Should().Contain(ids);
    }

    [Fact]
    public void Learners_paid_short_by_different_amounts_stay_apart()
    {
        TestSchool school = TestSchool.Clean();
        int turn = 1;
        foreach (string id in school.PlainBilled(TestSchool.Senior).Take(3))
        {
            Centavos less = new(turn++ * 100);
            TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.Status == BillingLineStatus.Paid, l => l with { ReceivedAmount = l.Amount - less });
            school.EditPayments(id, p => p with { Amount = p.Amount - less });
        }

        school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.PaidShort, VoucherCodes.PaidShort, VoucherCodes.PaidShort);
    }

    [Fact]
    public void Payments_that_are_still_being_posted_are_one_finding()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Senior).Take(9)];
        TestSchool.Remove(school.Payments, p => ids.Contains(p.LearnerId));

        VoucherFinding finding = Only(school, VoucherCodes.PaymentDiffers);

        finding.Problem.Should().Contain("9 learners").And.Contain("bill-shs-voucher-1");
        finding.Action.Should().Contain("still being posted");
        finding.Records.Select(r => r.Id).Should().Contain(ids);
    }

    private static List<string> SentUnder(TestSchool school, string programme) =>
        [.. school.Lines.Where(l => l.ProgrammeId == programme && l.Status == BillingLineStatus.Sent).Select(l => l.LearnerId).Distinct()];

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems)[..Math.Min(2_000, PlantedMistakeTests.Messages(problems).Length)]);
        return problems[0];
    }
}
