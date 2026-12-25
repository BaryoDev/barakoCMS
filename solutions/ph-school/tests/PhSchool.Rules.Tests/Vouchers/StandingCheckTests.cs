using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Each check at its edge: the case that must be found next to the one that must not.</summary>
public class StandingCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;

    public StandingCheckTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[5];
    }

    [Theory]
    [InlineData("2027-09-30", false)]
    [InlineData("2027-10-01", true)]
    public void Enrolling_on_the_cut_off_day_is_in_time_and_the_day_after_is_not(string enrolledOn, bool isLate)
    {
        _school.EditEnrolment(_learner, e => e with { EnrolledOn = DateOnly.Parse(enrolledOn) });
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month < 10);

        Codes().Should().Equal(isLate ? [VoucherCodes.EnrolledLate] : []);
    }

    [Theory]
    [InlineData("2027-09-30", false)]
    [InlineData("2027-09-29", true)]
    public void Leaving_on_the_cut_off_day_is_late_enough_and_the_day_before_is_not(string leftOn, bool isEarly)
    {
        _school.EditEnrolment(_learner, e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = DateOnly.Parse(leftOn) });
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month > 9);

        Codes().Should().Equal(isEarly ? [VoucherCodes.LeftEarly] : []);
    }

    [Fact]
    public void Leaving_and_coming_back_before_the_cut_off_is_fine()
    {
        _school.EditEnrolment(_learner, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 7, 9) });
        _school.Enrolments.Add(new Enrolment("came-back", _learner, TestSchool.Year, _school.Line(_learner).GradeLevel, "section-x", EnrolmentStatus.Enrolled, new DateOnly(2027, 8, 2), null));

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void An_instalment_is_checked_against_its_own_cut_off()
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[3];
        RuleSource source = _school.Programmes[0].CutOffs.Source;
        _school.EditProgramme(TestSchool.Senior, p => p with
        {
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(1, TestSchool.CutOff), new BillingCutOff(2, new DateOnly(2027, 10, 31))], source),
        });
        _school.EditEnrolment(senior, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 10, 15) });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.LeftEarly);
        finding.Records.Where(r => r.Kind == RecordKind.BillingLine).Select(r => r.Id).Should().Equal($"line-shs-voucher-{senior}-2");
    }

    [Fact]
    public void A_billed_learner_with_no_enrolment_is_not_also_reported_for_attendance_or_papers()
    {
        TestSchool.Remove(_school.Enrolments, e => e.LearnerId == _learner);
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == _learner);
        TestSchool.Remove(_school.Documents, d => d.LearnerId == _learner);
        TestSchool.Remove(_school.Charges, c => c.LearnerId == _learner);

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.NoEnrolment);
        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Rule.Should().Be(Ra12327.FalseClaims);
    }

    [Fact]
    public void A_cancelled_line_for_a_learner_who_never_enrolled_is_fine()
    {
        TestSchool.Remove(_school.Enrolments, e => e.LearnerId == _learner);
        TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner);
        _school.EditLines(_learner, l => l with { Status = BillingLineStatus.Cancelled });
        _school.Summarise();

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void One_day_present_is_not_never_attended()
    {
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner, a => a with { DaysPresent = 0 });
        Codes().Should().Equal(VoucherCodes.NeverAttended);

        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month == 10, a => a with { DaysPresent = 1 });
        Codes().Should().Equal(VoucherCodes.AttendanceStartsLate);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public void A_short_absence_at_the_start_is_not_reported(int schoolDays, bool isReported)
    {
        TestSchool.Remove(_school.Attendance, a => a.Month.Month != 7);
        TestSchool.Edit(_school.Attendance, _ => true, a => a with { SchoolDays = schoolDays, DaysPresent = a.LearnerId == _learner ? 0 : 5 });

        Codes().Should().Equal(isReported ? [VoucherCodes.NeverAttended] : []);
    }

    [Fact]
    public void Coming_back_after_a_long_absence_is_not_stopping()
    {
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month is 8 or 9, a => a with { DaysPresent = a.LearnerId == _learner ? 0 : a.DaysPresent });

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void Being_absent_only_after_the_cut_off_does_not_touch_the_bill()
    {
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month == 10, a => a with { DaysPresent = 0 });

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_section_that_has_not_filed_September_is_not_reported_as_absent()
    {
        string section = _school.Enrolments.Single(e => e.LearnerId == _learner && e.SchoolYear == TestSchool.Year).SectionId!;
        HashSet<string> members = [.. _school.Enrolments.Where(e => e.SectionId == section).Select(e => e.LearnerId)];
        TestSchool.Remove(_school.Attendance, a => members.Contains(a.LearnerId) && a.Month.Month >= 9);

        members.Should().HaveCountGreaterThan(5);
        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_month_half_the_section_has_and_one_learner_lacks_counts_but_a_month_just_begun_does_not()
    {
        string section = _school.Enrolments.Single(e => e.LearnerId == _learner && e.SchoolYear == TestSchool.Year).SectionId!;
        List<string> members = [.. _school.Enrolments.Where(e => e.SectionId == section && e.LearnerId != _learner).Select(e => e.LearnerId).Order(StringComparer.Ordinal)];
        TestSchool.Remove(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month >= 9);
        Codes().Should().Equal(VoucherCodes.AttendanceStops);

        HashSet<string> notFiled = [.. members.Skip(3)];
        TestSchool.Remove(_school.Attendance, a => notFiled.Contains(a.LearnerId) && a.Month.Month >= 9);
        notFiled.Should().HaveCountGreaterThan(10);
        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_section_with_no_attendance_at_all_is_one_thing_to_ask_for()
    {
        string section = _school.Enrolments.Single(e => e.LearnerId == _learner && e.SchoolYear == TestSchool.Year).SectionId!;
        HashSet<string> members = [.. _school.Enrolments.Where(e => e.SectionId == section).Select(e => e.LearnerId)];
        TestSchool.Remove(_school.Attendance, a => members.Contains(a.LearnerId));

        Codes().Should().BeEmpty();
        VoucherCheck.Run(_school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.InputMissing)
            .Which.Problem.Should().Contain(section);
    }

    [Fact]
    public void Months_only_a_few_of_the_section_filed_do_not_make_a_learner_absent()
    {
        string section = SectionOf(_learner);
        HashSet<string> notFiled = [.. _school.Enrolments.Where(e => e.SectionId == section && e.LearnerId != _learner).Select(e => e.LearnerId).Order(StringComparer.Ordinal).Skip(3)];
        _school.EditEnrolment(_learner, e => e with { EnrolledOn = TestSchool.FirstDay });
        TestSchool.Remove(_school.Attendance, a => (a.LearnerId == _learner || notFiled.Contains(a.LearnerId)) && a.Month.Month > 6);
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner, a => a with { DaysPresent = 0 });

        Codes().Should().BeEmpty();
    }

    [Theory]
    [InlineData("2027-09-30", false)]
    [InlineData("2027-10-04", true)]
    public void A_missing_leaving_date_matters_only_when_the_return_was_after_the_cut_off(string cameBack, bool isReported)
    {
        _school.EditEnrolment(_learner, e => e with { Status = EnrolmentStatus.Dropped });
        _school.Enrolments.Add(new Enrolment("back", _learner, TestSchool.Year, _school.Line(_learner).GradeLevel, SectionOf(_learner), EnrolmentStatus.Enrolled, DateOnly.Parse(cameBack), null));

        Codes().Should().Equal(isReported ? [VoucherCodes.LeftDateMissing] : []);
    }

    [Theory]
    [InlineData("2027-07-09", "2027-07-09", false)]
    [InlineData("2027-08-20", "2027-07-09", true)]
    [InlineData(null, "2027-07-09", true)]
    public void Two_enrolments_that_overlap_are_reported_and_a_change_of_section_is_not(string? leftOn, string startedOn, bool isReported)
    {
        _school.EditEnrolment(_learner, e => e with { LeftOn = leftOn is null ? null : DateOnly.Parse(leftOn) });
        _school.Enrolments.Add(new Enrolment("second", _learner, TestSchool.Year, _school.Line(_learner).GradeLevel, SectionOf(_learner), EnrolmentStatus.Enrolled, DateOnly.Parse(startedOn), null));

        Codes().Should().Equal(isReported ? [VoucherCodes.TwoEnrolments] : []);
    }

    [Theory]
    [InlineData(12, 12, false)]
    [InlineData(12, 13, true)]
    [InlineData(12, -1, true)]
    [InlineData(0, 5, true)]
    [InlineData(32, 20, true)]
    public void Attendance_that_cannot_be_is_reported(int schoolDays, int present, bool isReported)
    {
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month == 6, a => a with { SchoolDays = schoolDays, DaysPresent = present });

        Codes().Should().Equal(isReported ? [VoucherCodes.AttendanceNotPossible] : []);
    }

    [Fact]
    public void Two_different_rows_for_one_month_are_reported_and_the_same_row_twice_is_not()
    {
        MonthlyAttendance row = _school.Attendance.First(a => a.LearnerId == _learner);
        _school.Attendance.Add(row);
        Codes().Should().BeEmpty();

        _school.Attendance.Add(row with { DaysPresent = 0 });
        Codes().Should().Equal(VoucherCodes.AttendanceNotPossible);
    }

    [Fact]
    public void A_month_that_is_not_in_the_school_year_is_reported()
    {
        TestSchool.Edit(_school.Attendance, a => a.LearnerId == _learner && a.Month.Month == 6, a => a with { Month = a.Month.AddYears(-1) });

        Codes().Should().Equal(VoucherCodes.AttendanceNotPossible);
    }

    [Fact]
    public void A_wrong_count_for_a_whole_section_is_one_finding()
    {
        string section = SectionOf(_learner);
        HashSet<string> members = [.. _school.Enrolments.Where(e => e.SectionId == section).Select(e => e.LearnerId)];
        TestSchool.Edit(_school.Attendance, a => members.Contains(a.LearnerId) && a.Month.Month == 7, a => a with { SchoolDays = 2 });

        Codes().Should().Equal(VoucherCodes.AttendanceNotPossible);
    }

    private string SectionOf(string id) => _school.Enrolments.First(e => e.LearnerId == id && e.SchoolYear == TestSchool.Year).SectionId!;

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
