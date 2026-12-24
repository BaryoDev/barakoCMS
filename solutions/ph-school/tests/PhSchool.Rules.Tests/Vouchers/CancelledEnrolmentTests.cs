using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class CancelledEnrolmentTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    public void An_enrolment_cancelled_on_or_after_the_cut_off_is_rightly_billed(int daysAfter)
    {
        (TestSchool school, string id) = Cancelled(TestSchool.CutOff.AddDays(daysAfter));

        school.Lines.Should().Contain(l => l.LearnerId == id);
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void An_enrolment_cancelled_the_day_before_the_cut_off_is_an_error_that_says_what_happened()
    {
        (TestSchool school, string id) = Cancelled(TestSchool.CutOff.AddDays(-1));

        VoucherFinding finding = school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.EnrolmentCancelled);
        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Problem.Should().Be($"The enrolment of learner {id} was cancelled before the billing cut-off.");
        finding.Evidence.Should().Contain("cancelled on 2027-09-29").And.Contain("the cut-off is 2027-09-30").And.NotContain("never became");
        finding.Action.Should().NotContain("goes back");
    }

    [Fact]
    public void A_cancelled_application_never_was_an_enrolment()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Cancelled, EnrolledOn = null });

        VoucherFinding finding = school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.NoEnrolment);
        finding.Evidence.Should().Contain("never became an enrolment");
    }

    [Fact]
    public void With_no_cut_off_known_a_cancelled_enrolment_is_noted_and_not_judged()
    {
        (TestSchool school, string id) = Cancelled(new DateOnly(2027, 7, 1));
        school.EditProgramme(TestSchool.Esc, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown("Not published yet.") });

        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords());

        findings.Where(f => f.Severity != FindingSeverity.Info).Should().BeEmpty();
        findings.Should().ContainSingle(f => f.Code == VoucherCodes.RuleUnknown && f.Problem.Contains("cut-off"))
            .Which.Records.Should().Contain(r => r.Id == school.Line(id).Id);
    }

    [Fact]
    public void A_mistaken_enrolment_that_was_cancelled_and_entered_again_leaves_only_the_second()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        GradeLevel lastYear = new(school.GradeOf(id).Value - 1);
        Enrolment right = school.Enrolments.Single(e => e.LearnerId == id && e.SchoolYear == TestSchool.Year);
        school.Enrolments.Add(right with { Id = "mistake", GradeLevel = lastYear, Status = EnrolmentStatus.Cancelled, LeftOn = right.EnrolledOn!.Value.AddDays(1) });

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_learner_cancelled_early_who_came_back_too_late_is_still_found()
    {
        (TestSchool school, string id) = Cancelled(new DateOnly(2027, 8, 20));
        school.Enrolments.Add(new Enrolment("back", id, TestSchool.Year, school.GradeOf(id), null, EnrolmentStatus.Enrolled, new DateOnly(2027, 10, 4), null));

        school.Problems().Should().ContainSingle(f => f.Severity == FindingSeverity.Error).Which.Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void Leaving_a_learner_cancelled_early_off_the_bill_is_right()
    {
        (TestSchool school, string id) = Cancelled(new DateOnly(2027, 8, 20));
        TestSchool.Remove(school.Lines, l => l.LearnerId == id);
        TestSchool.Remove(school.Credits, c => c.LearnerId == id);
        school.Summarise();

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_learner_cancelled_after_the_cut_off_and_left_off_the_bill_is_missed()
    {
        (TestSchool school, string id) = Cancelled(TestSchool.CutOff.AddDays(3));
        TestSchool.Remove(school.Lines, l => l.LearnerId == id);
        school.Summarise();

        school.Problems().Should().ContainSingle().Which.Code.Should().Be(VoucherCodes.NotBilled);
    }

    private static (TestSchool School, string Learner) Cancelled(DateOnly on)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Cancelled, LeftOn = on });
        school.Attendance.RemoveAll(a => a.LearnerId == id && a.Month >= on);
        return (school, id);
    }
}
