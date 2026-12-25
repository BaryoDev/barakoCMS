using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>What a registrar reads. The wording must fit the number of records and the state of the bill.</summary>
public class PlainWordsTests
{
    private readonly TestSchool _school = TestSchool.Clean();

    [Fact]
    public void No_message_uses_a_bracket_plural_a_raw_paper_code_or_commas_between_people()
    {
        HashSet<string> messages = [.. VoucherCheck.Run(_school.ToRecords()).Select(f => f.Message)];
        foreach (PlantedMistake mistake in PlantedMistakes.All)
        {
            TestSchool school = TestSchool.Clean();
            mistake.Plant(school, new Random(5));
            messages.UnionWith(VoucherCheck.Run(school.ToRecords()).Select(f => f.Message));
        }

        messages.Should().HaveCountGreaterThan(PlantedMistakes.All.Count);
        messages.Where(m => m.Contains("(s)")).Should().BeEmpty();
        messages.Where(m => m.Contains("signed-grant-form") || m.Contains("previous-report-card")).Should().BeEmpty();
        messages.Where(m => Regex.IsMatch(m, @"learner-\w+, learner-")).Should().BeEmpty();
        messages.Where(m => Regex.IsMatch(m, @"\ba [aeio]\w+ (subsidy|grant)|(?<![-\w.,])1 (?!is\b|was\b|has\b|does\b)\w+s\b|\.\.|  ")).Should().BeEmpty();
    }

    [Fact]
    public void A_bill_paid_late_is_not_called_right_in_everything()
    {
        TestSchool.Edit(_school.Bills, b => b.BillingId == "bill-shs-voucher-1", b => b with { PaidOn = TestSchool.PapersCompleteOn.AddDays(61) });
        _school.AsOf = new DateOnly(2028, 2, 1);

        VoucherCheck.Run(_school.ToRecords()).Single(f => f.Code == VoucherCodes.PaidLate).Action.Should().NotContain("Nothing on the bill is wrong");
    }

    [Theory]
    [InlineData(BillingLineStatus.Draft, "before the bill goes out")]
    [InlineData(BillingLineStatus.Sent, "already sent")]
    [InlineData(BillingLineStatus.Paid, "already paid")]
    public void Two_schools_that_bill_one_learner_are_told_by_the_state_of_the_bill(BillingLineStatus state, string expected)
    {
        string id = _school.PlainBilled(TestSchool.Esc)[0];
        _school.Transfers.Add(new TransferRecord("transfer-x", id, "school-b", TestSchool.Year, _school.GradeOf(id), TestSchool.Esc, true));
        _school.Pay(id);
        _school.EditLines(id, l => l with { Status = state, ReceivedAmount = state == BillingLineStatus.Paid ? l.Amount : null, ReceivedOn = state == BillingLineStatus.Paid ? TestSchool.PaidOn : null });
        _school.Payments.RemoveAll(p => p.LearnerId == id && state != BillingLineStatus.Paid);

        _school.Problems().Single(f => f.Code == VoucherCodes.BilledByTwoSchools).Action.Should().Contain(expected);
    }

    [Fact]
    public void Learners_without_a_section_are_called_by_their_grade()
    {
        string id = _school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(_school.Enrolments, e => e.LearnerId == id, e => e with { SectionId = null });
        _school.Attendance.RemoveAll(a => a.LearnerId == id);

        VoucherCheck.Run(_school.ToRecords()).Select(f => f.Problem)
            .Should().Contain($"Attendance for {_school.GradeOf(id)} learners without a section has not been supplied.");
    }

    [Fact]
    public void A_pending_grant_may_only_have_to_be_marked_active()
    {
        string id = _school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(_school.Grants, g => g.LearnerId == id, g => g with { Status = GrantStatus.Pending });

        _school.Problems().Should().ContainSingle().Which.Action.Should().Contain("mark it active").And.NotContain("enter the grant");
    }

    [Fact]
    public void A_waived_paper_is_said_to_be_waived_and_not_on_file()
    {
        string id = _school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(_school.Documents, d => d.LearnerId == id && d.Kind == "signed-grant-form", d => d with { IsWaived = true, ReceivedOn = null });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.DocumentsMissing);
        finding.Evidence.Should().Contain("signed grant form").And.Contain("waived").And.Contain("not on file");
    }

    [Fact]
    public void An_LRN_that_the_learner_record_has_is_copied_and_not_asked_for_again()
    {
        string id = _school.PlainBilled(TestSchool.Esc)[0];
        _school.EditLines(id, l => l with { Lrn = null });

        _school.Problems().Should().ContainSingle().Which.Action.Should().StartWith("Copy the LRN from the learner record").And.NotContain("Get the LRN");
    }

    [Fact]
    public void What_was_not_supplied_is_said_with_a_verb_that_fits()
    {
        VoucherRecords bare = _school.ToRecords() with
        {
            Attendance = null, Charges = null, SubsidyCredits = null, Documents = null, BillingSummary = null, Slots = null, TransferRecords = null, SubsidyPayments = null, Receivables = null,
        };

        VoucherCheck.Run(bare).Where(f => f.Code == VoucherCodes.InputMissing && f.Records.Count == 0).Select(f => $"{f.Problem} {f.Action}").Should().BeEquivalentTo(
            "Attendance for 2027-2028 has not been supplied. Add it and check again.",
            "Tuition charges for 2027-2028 have not been supplied. Add them and check again.",
            "Subsidy credits for 2027-2028 have not been supplied. Add them and check again.",
            "The list of documents on file for 2027-2028 has not been supplied. Add it and check again.",
            "The billing summary by grade for 2027-2028 has not been supplied. Add it and check again.",
            "The slot allotment for 2027-2028 has not been supplied. Add it and check again.",
            "Transfer records from other schools for 2027-2028 have not been supplied. Add them and check again.",
            "Payments of the programmes on the accounts for 2027-2028 have not been supplied. Add them and check again.",
            "Unpaid billings for 2027-2028 have not been supplied. Add them and check again.");
    }
}
