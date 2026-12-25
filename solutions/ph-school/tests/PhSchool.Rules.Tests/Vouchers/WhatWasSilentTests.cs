using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class WhatWasSilentTests
{
    [Theory]
    [InlineData("year", FindingSeverity.Warning)]
    [InlineData("month", FindingSeverity.Warning)]
    [InlineData("boxes", FindingSeverity.Warning)]
    [InlineData("letter and day", FindingSeverity.Info)]
    [InlineData("surname letter and day", FindingSeverity.Info)]
    public void One_child_on_two_records_is_asked_about(string how, FindingSeverity severity)
    {
        (TestSchool school, string id, string copy) = CopyOf(l => how switch
        {
            "year" => l with { BirthDate = l.BirthDate.AddYears(-1) },
            "month" => l with { BirthDate = l.BirthDate.AddMonths(1) },
            "boxes" => l with { LastName = l.FirstName, FirstName = l.LastName },
            "letter and day" => l with { FirstName = l.FirstName + "x", BirthDate = l.BirthDate.AddDays(1) },
            _ => l with { LastName = l.LastName.Replace("Halim", "Halin"), BirthDate = l.BirthDate.AddDays(-1) },
        });

        VoucherFinding question = VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.MaybeSameChild).Subject;

        question.Severity.Should().Be(severity);
        question.Records.Select(r => r.Id).Should().Contain([id, copy]);
    }

    [Theory]
    [InlineData("two years")]
    [InlineData("another middle name")]
    [InlineData("two parts of the date")]
    public void Two_children_who_differ_in_more_are_not_asked_about(string how)
    {
        (TestSchool school, _, _) = CopyOf(l => how switch
        {
            "two years" => l with { BirthDate = l.BirthDate.AddYears(-2) },
            "another middle name" => l with { BirthDate = l.BirthDate.AddYears(-1), MiddleName = "Iba" },
            _ => l with { BirthDate = l.BirthDate.AddYears(-1).AddDays(1) },
        });

        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.MaybeSameChild);
    }

    [Fact]
    public void An_instalment_that_was_never_billed_is_a_warning_once_its_cut_off_has_passed()
    {
        TestSchool school = WithTwoCutOffs(new DateOnly(2027, 10, 20));
        school.Lines.RemoveAll(l => l.Instalment == 2);
        school.Summarise();
        school.AsOf = new DateOnly(2027, 11, 20);

        VoucherFinding finding = Only(school, VoucherCodes.InstalmentNotBilled);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Problem.Should().Contain("Instalment 2").And.Contain(TestSchool.Senior);
        finding.Evidence.Should().Contain("2027-10-20");

        TestSchool notYet = WithTwoCutOffs(TestSchool.Clean().AsOf);
        notYet.Lines.RemoveAll(l => l.Instalment == 2);
        notYet.Summarise();
        notYet.Problems().Should().BeEmpty("the day of the cut-off has not passed");
    }

    [Fact]
    public void A_learner_left_off_the_bill_of_one_instalment_is_named()
    {
        TestSchool school = WithTwoCutOffs(new DateOnly(2027, 10, 20));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        TestSchool.Remove(school.Lines, l => l.LearnerId == id && l.Instalment == 2);

        Only(school, VoucherCodes.InstalmentNotBilled).Problem.Should().Contain($"Learner {id}").And.Contain("instalment 2");
    }

    [Fact]
    public void A_learner_who_left_before_the_second_cut_off_is_rightly_billed_for_the_first_only()
    {
        TestSchool school = WithTwoCutOffs(new DateOnly(2027, 10, 20));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        TestSchool.Remove(school.Lines, l => l.LearnerId == id && l.Instalment == 2);
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id && a.Month.Month == 10);
        school.EditEnrolment(id, e => e with { Status = EnrolmentStatus.TransferredOut, LeftOn = new DateOnly(2027, 10, 5) });
        Centavos billed = school.Lines.Single(l => l.LearnerId == id).Amount;
        TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = billed });
        school.Summarise();

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_grant_awarded_after_the_bill_is_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { AwardedOn = TestSchool.BilledOn.AddDays(1) });
        TestSchool.Edit(school.Grants, g => g.LearnerId != id, g => g with { AwardedOn = TestSchool.BilledOn });

        school.Problems().Should().BeEmpty();
        VoucherFinding question = Info(school, VoucherCodes.GrantAfterBill);

        question.Records.Should().Contain(r => r.Id == id);
        question.Evidence.Should().Contain("2027-10-02").And.Contain("2027-10-01").And.Contain("No official text that was read here");
    }

    [Fact]
    public void A_bill_dated_before_the_cut_off_it_bills_for_is_asked_about()
    {
        TestSchool school = TestSchool.Clean();
        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-esc", b => b with { BilledOn = TestSchool.CutOff.AddDays(-1) });

        school.Problems().Should().BeEmpty();
        VoucherFinding question = Info(school, VoucherCodes.BillBeforeCutOff);

        question.Records.Should().Contain(r => r.Id == "bill-esc");
        question.Evidence.Should().Contain("2027-09-29").And.Contain("2027-09-30").And.Contain("No official text that was read here");

        TestSchool.Edit(school.Bills, b => b.BillingId == "bill-esc", b => b with { BilledOn = TestSchool.CutOff });
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.BillBeforeCutOff);
    }

    [Fact]
    public void The_result_says_once_that_other_schools_were_not_compared()
    {
        Info(TestSchool.Clean(), VoucherCodes.OtherSchoolsNotCompared).Problem.Should().Contain("other schools");
    }

    [Theory]
    [InlineData("one letter")]
    [InlineData("same name")]
    public void Two_children_whom_somebody_compared_are_not_asked_about_again(string how)
    {
        (TestSchool school, string id, string copy) = CopyOf(l => how == "one letter" ? l with { FirstName = l.FirstName + "x" } : l);
        school.Problems().Concat(VoucherCheck.Run(school.ToRecords())).Should().Contain(f => f.Code == VoucherCodes.MaybeSameChild || f.Code == VoucherCodes.ProbableDuplicate);

        VoucherRecords settled = school.ToRecords() with { CheckedPairs = [new TwoChildren(copy, id, new DateOnly(2027, 8, 1))] };

        VoucherCheck.Run(settled).Should().NotContain(f => f.Code == VoucherCodes.MaybeSameChild || f.Code == VoucherCodes.ProbableDuplicate);
        VoucherCheck.Run(settled).Where(f => f.Severity != FindingSeverity.Info).Should().BeEmpty();
    }

    [Fact]
    public void Two_compared_children_with_one_LRN_are_still_an_error()
    {
        (TestSchool school, string id, string copy) = CopyOf(l => l);
        string lrn = school.Learner(id).Lrn!;
        TestSchool.Edit(school.Learners, l => l.Id == copy, l => l with { Lrn = lrn });
        school.EditLines(copy, l => l with { Lrn = lrn });

        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords() with { CheckedPairs = [new TwoChildren(id, copy, new DateOnly(2027, 8, 1))] });

        VoucherFinding error = findings.Should().ContainSingle(f => f.Severity == FindingSeverity.Error).Subject;
        error.Code.Should().Be(VoucherCodes.SameLrn);
        error.Evidence.Should().NotContain("one child entered twice");
    }

    /// <summary>A second billed learner made from the first, with its own numbers, papers and account.</summary>
    private static (TestSchool School, string Learner, string Copy) CopyOf(Func<Learner, Learner> change)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        const string copy = "learner-copy";
        GradeLevel grade = school.GradeOf(id);
        school.Learners.Add(change(school.Learner(id) with { Id = copy, Lrn = "999912345678" }));
        school.Enrol(copy, grade);
        school.Attend(copy, 1);
        school.Charges.Add(school.Charges.Single(c => c.LearnerId == id) with { LearnerId = copy });
        school.AddGrant(copy, TestSchool.Esc, grade, TestSchool.AmountFor(TestSchool.Esc, grade));
        school.Summarise();
        school.Slots.Clear();
        school.AllotSlotsExactly();
        return (school, id, copy);
    }

    private static TestSchool WithTwoCutOffs(DateOnly second)
    {
        TestSchool school = TestSchool.Clean();
        school.EditProgramme(TestSchool.Senior, p => p with
        {
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Known([new BillingCutOff(1, TestSchool.CutOff), new BillingCutOff(2, second)], p.CutOffs.Source),
        });
        return school;
    }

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
