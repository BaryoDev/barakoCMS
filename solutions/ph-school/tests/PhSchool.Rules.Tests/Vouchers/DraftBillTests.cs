using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>A draft is the last chance to find a mistake, so it is checked like a bill that was sent.</summary>
public class DraftBillTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;

    /// <summary>In the clean school this learner's grant already ended after the cut-off.</summary>
    private readonly string _oddity;

    public DraftBillTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[5];
        _oddity = _school.Grants.Single(g => g.Status == GrantStatus.Ended).LearnerId;
        TestSchool.Edit(_school.Lines, l => l.ProgrammeId == TestSchool.Esc && l.Status == BillingLineStatus.Sent, l => l with { Status = BillingLineStatus.Draft });
    }

    [Fact]
    public void A_draft_with_every_credit_posted_says_nothing_about_credits()
    {
        Codes(_school).Should().BeEmpty();
        Infos(VoucherCodes.CreditNotPosted).Should().NotContain(f => f.Records.Contains(new RecordRef(RecordKind.Programme, TestSchool.Esc)));
    }

    [Fact]
    public void A_credit_not_posted_yet_is_one_note_for_the_whole_draft_and_no_warning()
    {
        string second = _school.PlainBilled(TestSchool.Esc)[6];
        TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner || c.LearnerId == second);

        Codes(_school).Should().BeEmpty();
        VoucherFinding note = Infos(VoucherCodes.CreditNotPosted).Should().ContainSingle(f => f.Records.Contains(new RecordRef(RecordKind.Programme, TestSchool.Esc))).Subject;
        note.Records.Where(r => r.Kind == RecordKind.Learner).Select(r => r.Id).Should().BeEquivalentTo(_learner, second);
    }

    [Fact]
    public void A_credit_voided_and_posted_again_is_fine_and_voided_again_is_not()
    {
        SubsidyCredit credit = _school.Credits.Single(c => c.LearnerId == _learner);
        _school.ReverseCredit(_learner);
        _school.Credits.Add(credit with { Id = "credit-again" });
        Codes(_school).Should().BeEmpty();

        _school.Credits.Add(credit with { Id = "credit-again-void", Amount = -credit.Amount });
        Codes(_school).Should().Equal(VoucherCodes.CreditVoided);
    }

    [Fact]
    public void A_whole_year_credit_corrected_to_the_instalment_that_was_paid_is_not_a_voided_one()
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[4];
        SubsidyCredit whole = _school.Credits.Single(c => c.LearnerId == senior);
        _school.ReverseCredit(senior);
        _school.Credits.Add(whole with { Id = "credit-first", Amount = _school.Lines.Single(l => l.LearnerId == senior && l.Instalment == 1).Amount });

        Codes(_school).Should().BeEmpty();
        Infos(VoucherCodes.CreditNotPosted).Should().ContainSingle().Which.Records.Should().Contain(new RecordRef(RecordKind.Learner, senior));
    }

    [Theory]
    [InlineData(BillingLineStatus.Draft, 1)]
    [InlineData(BillingLineStatus.Sent, 0)]
    public void A_grant_that_ended_after_the_cut_off_is_a_note_only_while_the_bill_is_a_draft(BillingLineStatus status, int notes)
    {
        _school.EditLines(_learner, l => l with { Status = status });
        EndGrant(new DateOnly(2027, 10, 10));

        Codes(_school).Should().BeEmpty();
        Infos(VoucherCodes.GrantEnded).Should().HaveCount(notes);
    }

    [Fact]
    public void A_grant_that_ended_with_no_cut_off_known_is_a_note_that_names_the_learner()
    {
        _school.EditProgramme(TestSchool.Esc, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown("Not read.") });
        EndGrant(new DateOnly(2027, 7, 1));

        Codes(_school).Should().BeEmpty();
        Infos(VoucherCodes.GrantEnded).Should().Contain(f => f.Problem.Contains(_learner));
    }

    [Fact]
    public void A_grant_taken_back_after_the_cut_off_with_its_credit_voided_is_one_finding_that_names_both()
    {
        EndGrant(new DateOnly(2027, 10, 10));
        _school.ReverseCredit(_learner);

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.CreditVoided);
        finding.Evidence.Should().Contain("2027-10-10");
        finding.Records.Should().Contain(new RecordRef(RecordKind.Grant, $"grant-esc-{_learner}"));
        Infos(VoucherCodes.GrantEnded).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_learner_who_left_early_and_lost_the_credit_for_it_is_one_finding(bool isDraft)
    {
        _school.EditEnrolment(_learner, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 8, 20) });
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month > 8);
        if (isDraft)
        {
            _school.ReverseCredit(_learner);
        }
        else
        {
            _school.EditLines(_learner, l => l with { Status = BillingLineStatus.Sent });
            TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner);
        }

        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = c.Tuition + c.OtherFees - c.Discounts });

        Codes(_school).Should().Equal(VoucherCodes.LeftEarly);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2027-07-01")]
    public void A_grant_that_ended_and_the_credit_voided_for_the_draft_instalment_are_one_finding(string? endedOn)
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[4];
        SubsidyCredit whole = _school.Credits.Single(c => c.LearnerId == senior);
        Centavos draft = _school.Lines.Single(l => l.LearnerId == senior && l.Instalment == 2).Amount;
        _school.Credits.Add(whole with { Id = "credit-half-void", Amount = -draft });
        Codes(_school).Should().Equal(VoucherCodes.CreditVoided);

        TestSchool.Edit(_school.Grants, g => g.LearnerId == senior, g => g with
        {
            Status = GrantStatus.Ended,
            EndedOn = endedOn is null ? null : DateOnly.Parse(endedOn),
        });
        Codes(_school).Should().Equal(VoucherCodes.GrantEnded);
    }

    [Fact]
    public void A_draft_with_no_summary_is_said()
    {
        TestSchool.Remove(_school.Summary, s => s.ProgrammeId == TestSchool.Esc);

        Codes(_school).Should().BeEmpty();
        Infos(VoucherCodes.NoSummary).Should().ContainSingle().Which.Records.Should().Contain(new RecordRef(RecordKind.Billing, "bill-esc"));
    }

    private void EndGrant(DateOnly on) =>
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { Status = GrantStatus.Ended, EndedOn = on });

    private List<VoucherFinding> Infos(string code) =>
        [.. VoucherCheck.Run(_school.ToRecords()).Where(f => f.Code == code && f.Severity == FindingSeverity.Info && f.Records.All(r => r.Id != _oddity))];

    private static List<string> Codes(TestSchool school) => [.. school.Problems().Select(f => f.Code)];
}
