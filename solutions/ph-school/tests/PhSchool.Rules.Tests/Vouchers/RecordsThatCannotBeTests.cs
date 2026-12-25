using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Records that contradict each other or the calendar, and that the check once passed over in silence.</summary>
public class RecordsThatCannotBeTests
{
    [Fact]
    public void A_learner_on_the_sheets_only_after_the_cut_off_is_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month.Month < 10);

        VoucherFinding finding = Only(school, VoucherCodes.AttendanceStartsLate);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Evidence.Should().Contain("2027-10").And.Contain("2027-09-30");
        finding.Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void A_learner_absent_for_the_first_month_only_is_not_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month.Month < 9);

        school.Problems().Should().BeEmpty();
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(10, true)]
    public void A_few_days_missed_before_the_cut_off_are_not_asked_about(int daysInJune, bool isReported)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.EditProgramme(TestSchool.Esc, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(null, new DateOnly(2027, 6, 30))], p.CutOffs.Source) });
        TestSchool.Edit(school.Attendance, a => a.Month.Month == 6, a => a with { SchoolDays = daysInJune, DaysPresent = 5 });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month.Month == 6);

        school.Problems().Where(f => f.Records.Any(r => r.Id == id)).Select(f => f.Code).Should().Equal(isReported ? [VoucherCodes.AttendanceStartsLate] : []);
    }

    [Fact]
    public void The_credit_of_a_whole_year_for_a_learner_who_left_between_the_halves_is_asked_about()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2027, 12, 10));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        DateOnly left = new(2027, 10, 5);
        school.EditEnrolment(id, e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = left });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month.Month == 10);
        TestSchool.Remove(school.Lines, l => l.LearnerId == id && l.Instalment == 2);
        school.Summarise();
        Centavos half = school.Line(id).Amount;

        VoucherFinding finding = Only(school, VoucherCodes.CreditDiffers);

        finding.Evidence.Should().Contain("2027-10-05").And.Contain("2028-01-31").And.Contain($"PHP {half}");

        TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = half });
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_learner_marked_as_left_who_is_on_later_sheets_is_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        school.AsOf = new DateOnly(2027, 12, 15);
        string id = school.PlainBilled(TestSchool.Esc)[0];
        school.EditEnrolment(id, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = new DateOnly(2027, 9, 30) });

        VoucherFinding finding = Only(school, VoucherCodes.PresentAfterLeaving);

        finding.Evidence.Should().Contain("2027-09-30").And.Contain("2027-10");
        finding.Records.Should().Contain(r => r.Id == "enrolment-" + id);

        TestSchool.Edit(school.Attendance, a => a.LearnerId == id && a.Month.Month == 10, a => a with { DaysPresent = 0 });
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_paid_bill_without_a_line_is_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        school.Bills.Add(new BillingReceivable("bill-empty", TestSchool.Esc, TestSchool.PapersCompleteOn, TestSchool.PaidOn, TestSchool.BilledOn));

        Only(school, VoucherCodes.PaidBillWithoutLines).Records.Should().Contain(r => r.Id == "bill-empty");

        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-empty", b => b with { PaidOn = null });
        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void Papers_complete_after_the_payment_are_a_wrong_date()
    {
        TestSchool school = TestSchool.Clean();
        TestSchool.Edit(school.Bills, b => b.BillingId == TwoCutOffSchool.FirstBill, b => b with { DocumentsCompleteOn = TestSchool.PaidOn.AddDays(2) });

        VoucherFinding finding = Only(school, VoucherCodes.DateNotPossible);

        finding.Problem.Should().Contain(TwoCutOffSchool.FirstBill).And.Contain("papers");
        finding.Action.Should().StartWith("Check the dates");
    }

    [Theory]
    [InlineData(2025)]
    [InlineData(1915)]
    [InlineData(2030)]
    public void A_birth_year_that_cannot_be_is_asked_about_without_writing_it_down(int year)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Learners, l => l.Id == id, l => l with { BirthDate = new DateOnly(year, l.BirthDate.Month, 5) });

        VoucherFinding finding = Only(school, VoucherCodes.BirthDateNotPossible);

        finding.Message.Should().NotContain(year.ToString()).And.Contain("assumption");
        finding.Records.Should().Contain(r => r.Id == id);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(-1, false)]
    [InlineData(-2, false)]
    [InlineData(-3, true)]
    public void A_grade_that_does_not_follow_the_one_of_last_year_is_asked_about(int above, bool isReported)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc).First(x => school.GradeOf(x).Value == 9);
        TestSchool.Edit(school.Enrolments, e => e.LearnerId == id && e.SchoolYear == TestSchool.LastYear, e => e with { GradeLevel = new GradeLevel(9 + above) });

        school.Problems().Select(f => f.Code).Should().Equal(isReported ? [VoucherCodes.GradeDoesNotFollow] : []);
    }

    [Theory]
    [InlineData("other sex, surname one letter off", FindingSeverity.Info)]
    [InlineData("first names turned round", FindingSeverity.Warning)]
    [InlineData("birth year ten off", FindingSeverity.Warning)]
    public void One_child_on_two_records_is_seen_in_these_ways_too(string how, FindingSeverity severity)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Learners, l => l.Id == id, l => l with { FirstName = "Tala Bituin" });
        PlantedMistakes.AddLookAlike(school, id, l => how switch
        {
            "first names turned round" => l with { FirstName = "Bituin Tala" },
            "birth year ten off" => l with { BirthDate = l.BirthDate.AddYears(-10) },
            _ => l with { LastName = l.LastName + "x", Sex = l.Sex == Sex.Male ? Sex.Female : Sex.Male },
        });

        VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.MaybeSameChild).Which.Severity.Should().Be(severity);
    }

    [Fact]
    public void Twins_of_two_sexes_with_names_one_letter_apart_are_not_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Learners, l => l.Id == id, l => l with { FirstName = "Lakano", Sex = Sex.Male });
        PlantedMistakes.AddLookAlike(school, id, l => l with { FirstName = "Lakana", Sex = Sex.Female });

        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.MaybeSameChild);
    }

    [Fact]
    public void The_whole_year_on_the_first_half_and_nothing_on_the_second_is_a_wrong_instalment()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Senior)[0];
        Centavos whole = school.Grants.Single(g => g.LearnerId == id).Amount;
        school.EditLines(id, l => l with { Amount = l.Instalment == 1 ? whole : Centavos.Zero, ReceivedAmount = l.Instalment == 1 ? whole : null });
        school.EditPayments(id, p => p with { Amount = whole });
        school.Summarise();

        Only(school, VoucherCodes.InstalmentWrong).Records.Should().Contain(r => r.Id == id);
    }

    [Fact]
    public void A_bill_dated_in_a_year_before_the_school_year_is_a_wrong_date()
    {
        TestSchool school = TestSchool.Clean();
        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-esc", b => b with { BilledOn = new DateOnly(2026, 10, 1) });

        VoucherFinding finding = Only(school, VoucherCodes.DateNotPossible);

        finding.Evidence.Should().Contain("2026-10-01");
        finding.Action.Should().Contain("Check the date").And.NotContain("programme office");
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.BillBeforeCutOff);
    }

    [Fact]
    public void A_grant_awarded_after_the_day_of_the_check_is_a_wrong_date()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { AwardedOn = school.AsOf.AddDays(1) });

        VoucherFinding finding = Only(school, VoucherCodes.DateNotPossible);

        finding.Records.Should().Contain(r => r.Id == id);
        finding.Action.Should().Contain("Check the date").And.NotContain("programme office");
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.GrantAfterBill);
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems));
        return problems[0];
    }
}
