using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class CoverageCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;

    public CoverageCheckTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[8];
    }

    [Fact]
    public void A_grade_that_is_not_billed_yet_is_one_finding_not_one_per_learner()
    {
        GradeLevel grade = new(9);
        TestSchool.Remove(_school.Lines, l => l.ProgrammeId == TestSchool.Esc && l.GradeLevel == grade);

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.NotBilled);
        finding.Records.Where(r => r.Kind == RecordKind.Grant).Should().HaveCountGreaterThan(5);
    }

    [Fact]
    public void Before_the_first_bill_nobody_is_reported_as_left_off_it()
    {
        TestSchool.Remove(_school.Lines, l => l.ProgrammeId == TestSchool.Esc);
        _school.Summarise();
        _school.EditProgramme(TestSchool.Esc, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown("Not read.") });

        _school.Problems().Should().BeEmpty();
        VoucherCheck.Run(_school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.NoBillingYet);
    }

    [Theory]
    [InlineData("never came")]
    [InlineData("stopped")]
    [InlineData("repeats")]
    [InlineData("not enrolled")]
    [InlineData("grant ended")]
    public void A_grantee_who_may_not_be_billed_is_rightly_left_off(string why)
    {
        TestSchool.Remove(_school.Lines, l => l.LearnerId == _learner);
        _school.Summarise();
        _school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.NotBilled);

        switch (why)
        {
            case "never came":
                TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner, a => a with { DaysPresent = 0 });
                break;
            case "stopped":
                TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month > 7, a => a with { DaysPresent = 0 });
                break;
            case "repeats":
                TestSchool.Edit(_school.Enrolments, e => e.LearnerId == _learner && e.SchoolYear == TestSchool.LastYear, e => e with { GradeLevel = _school.GradeOf(_learner) });
                break;
            case "not enrolled":
                TestSchool.Remove(_school.Enrolments, e => e.LearnerId == _learner);
                break;
            default:
                TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner);
                TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { Status = GrantStatus.Ended, EndedOn = new DateOnly(2027, 7, 1) });
                break;
        }

        _school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_bill_line_cancelled_and_not_replaced_is_named()
    {
        _school.EditLines(_learner, l => l with { Status = BillingLineStatus.Cancelled });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.NotBilled);
        finding.Evidence.Should().Contain($"line-esc-{_learner} was cancelled");
    }

    [Fact]
    public void Slots_exactly_used_are_fine_and_one_grantee_more_is_not()
    {
        SlotAllotment slot = _school.Slots.Single(s => s.GradeLevel == new GradeLevel(7));
        _school.Slots.Remove(slot);
        _school.Slots.Add(slot with { Slots = slot.Slots - 1 });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.OverSlots);
        finding.Evidence.Should().Contain($"Grade 7 has {slot.Slots - 1} slots");
    }

    [Fact]
    public void Slots_for_the_whole_programme_are_counted_over_all_grades()
    {
        int all = _school.Slots.Sum(s => s.Slots);
        _school.Slots.Clear();
        _school.Slots.Add(new SlotAllotment(TestSchool.Esc, TestSchool.Year, null, all));
        _school.Problems().Should().BeEmpty();

        _school.Slots[0] = _school.Slots[0] with { Slots = all - 2 };
        _school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.OverSlots);
    }

    [Fact]
    public void A_slot_refilled_after_a_grantee_left_needs_a_look_but_is_not_an_error()
    {
        _school.EditEnrolment(_learner, e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = new DateOnly(2027, 10, 20) });
        SlotAllotment slot = _school.Slots.Single(s => s.GradeLevel == _school.GradeOf(_learner));
        _school.Slots.Remove(slot);
        _school.Slots.Add(slot with { Slots = _school.Lines.Count(l => l.ProgrammeId == TestSchool.Esc && l.GradeLevel == slot.GradeLevel && l.Status != BillingLineStatus.Cancelled) - 1 });

        _school.Problems().Select(f => (f.Code, f.Severity)).Should().Equal((VoucherCodes.OverSlots, FindingSeverity.Warning));
    }

    [Fact]
    public void A_late_claim_for_last_year_on_this_years_bill_needs_a_look_and_nothing_more()
    {
        string left = _school.PlainWithoutGrant()[1];
        _school.Lines.Add(_school.Line(_learner) with { Id = "late-claim", SchoolYear = TestSchool.LastYear, LearnerId = left, Lrn = _school.Learner(left).Lrn, CertificateNumber = "CERT-OLD" });
        TestSchool.Remove(_school.Enrolments, e => e.LearnerId == left && e.SchoolYear == TestSchool.Year);
        _school.Problems().Select(f => (f.Code, f.Severity)).Should().Equal((VoucherCodes.SchoolYearDiffers, FindingSeverity.Warning));

        TestSchool.Edit(_school.Summary, s => s.BillingId == "bill-esc" && s.GradeLevel == _school.GradeOf(_learner), s => s with { Learners = s.Learners + 1, Total = s.Total + _school.Line(_learner).Amount });
        _school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.SchoolYearDiffers);
    }

    [Fact]
    public void Last_years_own_bill_is_left_alone_and_a_line_of_this_year_on_it_is_not()
    {
        foreach (string id in _school.PlainBilled(TestSchool.Esc).Take(5))
        {
            _school.Lines.Add(_school.Line(id) with { Id = "old-" + id, SchoolYear = TestSchool.LastYear, BillingId = "bill-old" });
        }

        _school.Summary.Add(new BillingSummaryLine("bill-old", TestSchool.Esc, new GradeLevel(7), 5, Centavos.FromPesos(48_500m)));
        _school.Problems().Should().BeEmpty();

        _school.EditLines(_learner, l => l.BillingId == "bill-esc" ? l with { BillingId = "bill-old" } : l);
        _school.Problems().Select(f => f.Code).Should().Contain(VoucherCodes.SchoolYearDiffers);
    }

    [Fact]
    public void A_whole_bill_dated_next_year_is_one_error()
    {
        foreach (string id in _school.PlainBilled(TestSchool.Esc).Take(5))
        {
            _school.Lines.Add(_school.Line(id) with { Id = "future-" + id, SchoolYear = new SchoolYear(2028), BillingId = "bill-future" });
        }

        _school.Problems().Select(f => (f.Code, f.Severity)).Should().Equal((VoucherCodes.SchoolYearDiffers, FindingSeverity.Error));
    }

    [Fact]
    public void A_summary_with_a_real_difference_is_reported_even_beside_a_wrong_grade()
    {
        _school.EditLines(_learner, l => l with { GradeLevel = new GradeLevel(l.GradeLevel.Value == 7 ? 8 : 7) });
        _school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.GradeDiffers);

        TestSchool.Edit(_school.Summary, s => s.ProgrammeId == TestSchool.Esc && s.GradeLevel == new GradeLevel(7), s => s with { Total = s.Total + new Centavos(300) });
        _school.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.GradeDiffers, VoucherCodes.SummaryDiffers);
    }
}
