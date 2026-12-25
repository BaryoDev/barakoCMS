using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>What is missing depends on the day: a cut-off that has not come asks for nothing, and a bill takes some days to make.</summary>
public class TimeOfTheYearTests
{
    private static readonly int Days = new VoucherCheckSettings().DaysToBill.Value;

    [Fact]
    public void The_days_a_school_has_to_make_a_bill_are_open_and_said_to_be_assumed()
    {
        new VoucherCheckSettings().DaysToBill.Source.Status.Should().Be(RuleStatus.Assumption);
        Days.Should().Be(30);
        VoucherCheck.Run(TestSchool.Clean().ToRecords()).Where(f => f.Code == VoucherCodes.RulesUnconfirmed).Should().NotBeEmpty()
            .And.OnlyContain(f => f.Evidence.Contains("days to make a bill"));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void A_second_half_that_nobody_billed_is_asked_about_after_the_days_to_make_a_bill(int daysAfter, bool isReported)
    {
        TestSchool school = TwoCutOffSchool.Make(TwoCutOffSchool.Second.AddDays(daysAfter));
        school.Lines.RemoveAll(l => l.Instalment == 2);
        school.Summarise();

        List<VoucherFinding> problems = school.Problems();

        problems.Select(f => f.Code).Should().Equal(isReported ? [VoucherCodes.InstalmentNotBilled] : []);
        if (isReported)
        {
            problems[0].Evidence.Should().Contain("30 days").And.Contain("assumption");
        }
    }

    [Fact]
    public void One_learner_left_off_a_bill_that_was_made_is_named_at_once()
    {
        TestSchool school = TwoCutOffSchool.Make(TwoCutOffSchool.Second.AddDays(3));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        TestSchool.Remove(school.Lines, l => l.LearnerId == id && l.Instalment == 2);
        school.Summarise();

        Only(school, VoucherCodes.InstalmentNotBilled).Problem.Should().Contain(id);
    }

    [Theory]
    [InlineData("2027-12-10", false)]
    [InlineData("2028-01-31", false)]
    [InlineData("2028-03-10", true)]
    public void A_newcomer_with_a_grant_is_missed_on_the_bill_only_after_a_cut_off_the_learner_was_here_for(string checkedOn, bool isReported)
    {
        TestSchool school = TwoCutOffSchool.Make(DateOnly.Parse(checkedOn));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        school.EditEnrolment(id, e => e with { EnrolledOn = new DateOnly(2027, 11, 8) });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id);
        TestSchool.Remove(school.Lines, l => l.LearnerId == id);
        TestSchool.Remove(school.Payments, p => p.LearnerId == id);
        TestSchool.Remove(school.Credits, c => c.LearnerId == id);
        school.Summarise();

        school.Problems().Select(f => f.Code).Should().Equal(isReported ? [VoucherCodes.NotBilled] : []);
    }

    [Theory]
    [InlineData("2027-10-05", FindingSeverity.Info)]
    [InlineData("2028-07-15", FindingSeverity.Warning)]
    public void Grants_that_were_never_billed_are_a_warning_once_a_cut_off_is_long_past(string checkedOn, FindingSeverity severity)
    {
        TestSchool school = NothingBilledUnderEsc(DateOnly.Parse(checkedOn));

        VoucherFinding finding = VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == (severity == FindingSeverity.Info ? VoucherCodes.NoBillingYet : VoucherCodes.ProgrammeNotBilled)).Subject;

        finding.Severity.Should().Be(severity);
        finding.Evidence.Should().Contain("active grants");
        school.Problems().Should().HaveCount(severity == FindingSeverity.Info ? 0 : 1);
    }

    [Theory]
    [InlineData("2028-06-30", false)]
    [InlineData("2028-07-01", true)]
    public void Without_a_cut_off_the_end_of_the_school_year_decides(string checkedOn, bool isReported)
    {
        TestSchool school = NothingBilledUnderEsc(DateOnly.Parse(checkedOn));
        school.EditProgramme(TestSchool.Esc, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown("Not read.") });

        IEnumerable<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords() with { YearEndsOn = new DateOnly(2028, 6, 30) });

        findings.Count(f => f.Code == VoucherCodes.ProgrammeNotBilled).Should().Be(isReported ? 1 : 0);
    }

    private static TestSchool NothingBilledUnderEsc(DateOnly asOf)
    {
        TestSchool school = TestSchool.Clean();
        school.AsOf = asOf;
        school.Lines.RemoveAll(l => l.ProgrammeId == TestSchool.Esc);
        school.Bills.RemoveAll(b => b.ProgrammeId == TestSchool.Esc);
        school.Bills.RemoveAll(b => b.PaidOn > asOf);
        school.Summarise();
        school.Credits.RemoveAll(c => c.ProgrammeId == TestSchool.Esc);
        if (asOf < TestSchool.PaidOn)
        {
            school.EditProgramme(TestSchool.Senior, p => p);
            TestSchool.Edit(school.Lines, l => l.Status == BillingLineStatus.Paid, l => l with { Status = BillingLineStatus.Sent, ReceivedAmount = null, ReceivedOn = null });
            school.Payments.Clear();
        }

        return school;
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems));
        return problems[0];
    }
}
