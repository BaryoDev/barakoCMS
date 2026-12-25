using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class MoneyThatWentTheWrongWayTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Money_sent_back_twice_is_a_warning(bool isOnTheBill)
    {
        TestSchool school = TestSchool.Clean();
        string id = isOnTheBill ? school.PlainBilled(TestSchool.Esc)[0] : school.PlainWithoutGrant()[0];
        Centavos amount = Centavos.FromPesos(9_000m);
        Post(school, "came", id, amount);
        Post(school, "back-1", id, -amount);
        Post(school, "back-2", id, -amount);

        VoucherFinding finding = Only(school, VoucherCodes.SentBackTooMuch);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Evidence.Should().Contain("PHP 9,000.00").And.Contain("PHP 18,000.00");
        finding.Records.Select(r => r.Id).Should().Contain([id, "back-1", "back-2"]);
        finding.Action.Should().StartWith("Look at the bank record");
    }

    [Fact]
    public void Money_sent_back_for_a_learner_for_whom_nothing_came_is_a_warning()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainWithoutGrant()[0];
        Post(school, "back", id, Centavos.FromPesos(-9_000m));

        Only(school, VoucherCodes.SentBackTooMuch).Evidence.Should().Contain("Nothing came in");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Money_that_came_and_went_back_once_is_no_mistake(bool isOnlyOnTheLine)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainWithoutGrant()[0];
        Centavos amount = Centavos.FromPesos(9_000m);
        if (isOnlyOnTheLine)
        {
            school.Lines.Add(new VoucherBillingLine("line-back", "bill-esc", TestSchool.Esc, id, TestSchool.Year, null, null, school.GradeOf(id), amount, BillingLineStatus.Cancelled, null, amount, TestSchool.PaidOn));
        }
        else
        {
            Post(school, "came", id, amount);
        }

        Post(school, "back", id, -amount);

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void Money_for_a_cancelled_first_half_is_not_put_on_the_second_half()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Senior)[0];
        VoucherBillingLine first = school.Lines.Single(l => l.LearnerId == id && l.Instalment == 1);
        TestSchool.Edit(school.Lines, l => l.Id == first.Id, l => l with { Status = BillingLineStatus.Cancelled, ReceivedAmount = null, ReceivedOn = null });
        TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.Instalment == 2, l => l with { Status = BillingLineStatus.Sent });
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.PaidLineCancelled);

        finding.Records.Select(r => r.Id).Should().Contain(first.Id);
        finding.Evidence.Should().Contain(first.Id).And.Contain($"PHP {first.Amount}");
        finding.Action.Should().StartWith("Look at the bank record").And.NotContain("mark the line paid");
    }

    [Fact]
    public void Money_on_the_account_of_a_learner_whose_only_line_was_cancelled_names_that_line()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        Centavos amount = school.Line(id).Amount;
        Post(school, "came", id, amount);
        school.EditLines(id, l => l with { Status = BillingLineStatus.Cancelled });
        school.Summarise();

        Only(school, VoucherCodes.MoneyWithoutClaim).Evidence.Should().Contain($"line-{TestSchool.Esc}-{id}");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Two_halves_with_the_right_total_are_only_divided_wrongly(bool isOnAccounts)
    {
        TestSchool school = TestSchool.Clean();
        string id = PaidForTheYear(school, 1_000m, -1_000m);
        if (!isOnAccounts)
        {
            school.Payments.Clear();
        }

        VoucherFinding finding = Only(school, VoucherCodes.PaymentDivided);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Evidence.Should().Contain("PHP 1,000.00").And.Contain("total is right");
        finding.Action.Should().NotContain("goes back").And.Contain("No money moves");
        finding.Records.Select(r => r.Id).Should().Contain(id);
    }

    [Fact]
    public void Two_halves_that_come_to_too_much_say_only_what_is_above_the_total()
    {
        TestSchool school = TestSchool.Clean();
        PaidForTheYear(school, 1_000m, -400m);

        Only(school, VoucherCodes.PaidTooMuch).Evidence.Should().Contain("PHP 600.00 too much");
    }

    private static string PaidForTheYear(TestSchool school, decimal first, decimal second)
    {
        string id = school.PlainBilled(TestSchool.Senior)[0];
        school.Pay(id);
        TestSchool.Edit(school.Lines, l => l.LearnerId == id, l => l with { ReceivedAmount = l.Amount + Centavos.FromPesos(l.Instalment == 1 ? first : second) });
        TestSchool.Edit(school.Payments, p => p.LearnerId == id, p => p with { Amount = school.Lines.Single(l => "payment-" + l.Id == p.Id).ReceivedAmount!.Value });
        return id;
    }

    private static void Post(TestSchool school, string payment, string learner, Centavos amount) =>
        school.Payments.Add(new SubsidyPayment(payment, learner, TestSchool.Esc, TestSchool.Year, amount, TestSchool.PaidOn));

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems).Replace("{", "(").Replace("}", ")"));
        return problems[0];
    }
}
