using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>What an honest school has in the middle of a year: money in parts, a paper still to come, a grant not yet billed.</summary>
public class SchoolsInOrderTests
{
    private static readonly Centavos FirstPart = Centavos.FromPesos(5_000m);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_first_part_that_the_account_shows_too_is_a_note_with_what_is_still_to_come(bool isOnAccounts)
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = PayAPart(school, isOnAccounts);
        long billed = school.Lines.Where(l => l.BillingId == "bill-esc" && l.Status == BillingLineStatus.Sent).Sum(l => l.Amount.Value);
        Centavos toCome = new(billed - (ids.Count * FirstPart.Value));

        school.Problems().Should().BeEmpty();
        VoucherFinding note = Info(school, VoucherCodes.PartPaid);

        ids.Should().HaveCountGreaterThan(20);
        note.Problem.Should().Contain("bill-esc").And.Contain($"{ids.Count} learners");
        note.Evidence.Should().Contain($"PHP {toCome} is still to come");
    }

    [Fact]
    public void A_first_part_that_the_account_shows_otherwise_is_a_warning()
    {
        TestSchool school = TestSchool.Clean();
        string id = PayAPart(school, isOnAccounts: true)[4];
        school.EditPayments(id, p => p with { Amount = p.Amount - new Centavos(1) });

        VoucherFinding finding = Only(school, VoucherCodes.PaymentDiffers);

        finding.Evidence.Should().Contain("PHP 4,999.99").And.Contain("PHP 0.01 apart");
    }

    [Fact]
    public void A_whole_amount_on_a_line_that_still_says_sent_is_a_warning()
    {
        TestSchool school = TestSchool.Clean();
        string id = PayAPart(school, isOnAccounts: false)[0];
        school.EditLines(id, l => l with { ReceivedAmount = l.Amount });

        Only(school, VoucherCodes.NotMarkedPaid).Action.Should().Contain("mark the line paid");
    }

    [Fact]
    public void A_first_part_dated_before_the_bill_is_a_warning()
    {
        TestSchool school = TestSchool.Clean();
        string id = PayAPart(school, isOnAccounts: false)[0];
        school.EditLines(id, l => l with { ReceivedOn = TestSchool.BilledOn.AddDays(-1) });

        Only(school, VoucherCodes.PaidBeforeBilled).Records.Should().Contain(r => r.Id == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_bill_paid_short_by_the_same_share_is_not_said_to_be_wrong_itself(bool isShare)
    {
        TestSchool school = TestSchool.Clean();
        foreach (string id in SentUnder(school, TestSchool.Esc))
        {
            school.Pay(id);
            Centavos came = isShare ? new Centavos(school.Line(id).Amount.Value * 5 / 9) : FirstPart;
            school.EditLines(id, l => l with { ReceivedAmount = came });
            school.EditPayments(id, p => p with { Amount = came });
        }

        VoucherFinding finding = Only(school, VoucherCodes.PaidShort);

        finding.Message.Should().NotContain("in the bill");
        finding.Evidence.Should().Contain("may be a first part");
        finding.Action.Should().Contain("add the rest");
    }

    [Fact]
    public void A_grant_that_waits_for_a_paper_is_a_note_that_names_the_paper()
    {
        (TestSchool school, string id) = NotBilled();
        TestSchool.Remove(school.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form");

        school.Problems().Should().BeEmpty();
        VoucherFinding note = Info(school, VoucherCodes.WaitingForPaper);

        note.Evidence.Should().Contain($"{id}: signed grant form");
        note.Action.Should().Contain("when the paper comes");
        note.Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void A_grant_with_all_its_papers_and_no_bill_is_still_a_warning()
    {
        (TestSchool school, string id) = NotBilled();

        Only(school, VoucherCodes.NotBilled).Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void A_waived_paper_is_not_coming_so_the_grant_is_not_waiting_for_it()
    {
        (TestSchool school, string id) = NotBilled();
        TestSchool.Edit(school.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form", d => d with { IsWaived = true, ReceivedOn = null });

        Only(school, VoucherCodes.NotBilled).Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void A_paper_that_nobody_has_on_file_does_not_excuse_a_learner_who_was_left_off()
    {
        (TestSchool school, _) = NotBilled();
        TestSchool.Remove(school.Documents, d => d.Kind == "signed-grant-form");

        school.Problems().Select(f => f.Code).Should().Contain(VoucherCodes.NotBilled);
    }

    private static (TestSchool School, string Learner) NotBilled()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Remove(school.Lines, l => l.LearnerId == id);
        TestSchool.Remove(school.Credits, c => c.LearnerId == id);
        school.Summarise();
        return (school, id);
    }

    private static List<string> PayAPart(TestSchool school, bool isOnAccounts)
    {
        List<string> ids = SentUnder(school, TestSchool.Esc);
        foreach (string id in ids)
        {
            school.EditLines(id, l => l with { ReceivedAmount = FirstPart, ReceivedOn = TestSchool.PaidOn });
            if (isOnAccounts)
            {
                school.Payments.Add(new SubsidyPayment("part-" + id, id, TestSchool.Esc, TestSchool.Year, FirstPart, TestSchool.PaidOn));
            }
        }

        return ids;
    }

    private static List<string> SentUnder(TestSchool school, string programme) =>
        [.. school.Lines.Where(l => l.ProgrammeId == programme && l.Status == BillingLineStatus.Sent).Select(l => l.LearnerId).Distinct()];

    private static VoucherFinding Info(TestSchool school, string code)
    {
        VoucherFinding note = VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == code).Subject;
        note.Severity.Should().Be(FindingSeverity.Info);
        return note;
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems));
        return problems[0];
    }
}
