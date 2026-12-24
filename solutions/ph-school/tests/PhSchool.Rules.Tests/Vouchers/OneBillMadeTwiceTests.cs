using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>The same half billed and paid twice must not be talked away as a wrong number.</summary>
public class OneBillMadeTwiceTests
{
    private static readonly DateOnly Autumn = new(2027, 10, 20);

    [Theory]
    [InlineData("2027-12-10")]
    [InlineData("2028-03-15")]
    public void A_second_bill_dated_before_the_missing_cut_off_may_be_one_bill_made_twice(string checkedOn)
    {
        TestSchool school = TwoCutOffSchool.Make(DateOnly.Parse(checkedOn));
        TwoCutOffSchool.BillAndPayTheSecond(school, Autumn, instalment: 1);
        Centavos again = TwoCutOffSchool.PaidFor(school, TwoCutOffSchool.SecondBill);

        VoucherFinding finding = Only(school, VoucherCodes.BillRepeats);

        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Evidence.Should().Contain("one bill that was made twice").And.Contain("2028-01-31").And.Contain($"PHP {again}");
        finding.Action.Should().StartWith("Look at the two bills").And.Contain("list").And.Contain("before you change a number");
        again.Should().BeGreaterThan(Centavos.Zero);
    }

    [Fact]
    public void Two_bills_with_no_day_are_not_called_a_wrong_number_while_the_second_cut_off_is_still_to_come()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2027, 12, 10));
        TestSchool.Edit(school.Lines, l => l.BillingId == TwoCutOffSchool.SecondBill, l => l with { Instalment = 1 });

        Only(school, VoucherCodes.BillRepeats).Action.Should().StartWith("Look at the two bills");
    }

    [Fact]
    public void A_second_bill_made_after_its_own_cut_off_is_still_read_as_a_wrong_number()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 15));
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 1), instalment: 1);

        VoucherFinding finding = Only(school, VoucherCodes.BillRepeats);

        finding.Evidence.Should().Contain("wrong instalment number");
        finding.Action.Should().StartWith("Look at the instalment number");
    }

    [Fact]
    public void Changing_the_number_does_not_silence_a_bill_made_twice()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2027, 12, 10));
        TwoCutOffSchool.BillAndPayTheSecond(school, Autumn, instalment: 2);

        VoucherFinding finding = Only(school, VoucherCodes.MaybeOneBillTwice);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Records.Select(r => r.Id).Should().Contain([TwoCutOffSchool.FirstBill, TwoCutOffSchool.SecondBill]);
        finding.Evidence.Should().Contain("2027-10-20").And.Contain("2028-01-31").And.Contain($"PHP {TwoCutOffSchool.PaidFor(school, TwoCutOffSchool.SecondBill)}");
        VoucherCheck.Run(school.ToRecords()).Should().NotContain(f => f.Code == VoucherCodes.BillBeforeCutOff);
    }

    [Fact]
    public void A_second_bill_made_after_its_cut_off_is_no_question()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 3, 15));
        TwoCutOffSchool.BillAndPayTheSecond(school, new DateOnly(2028, 2, 1), instalment: 2);

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void One_learner_billed_twice_before_the_second_cut_off_is_not_told_to_change_the_number_first()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2027, 12, 10));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.Instalment == 2, l => l with { Instalment = 1 });

        string action = Only(school, VoucherCodes.SameLearnerTwice).Action;

        action.Should().StartWith("Look at the bills").And.Contain("list").And.Contain("2028-01-31");
    }

    [Fact]
    public void The_rest_of_a_grant_on_a_new_bill_is_no_double_claim()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Esc).Take(8)];
        ids.ForEach(id => SplitInTwo(school, id, Centavos.FromPesos(5_000m)));

        school.Problems().Should().BeEmpty();
        VoucherCheck.Run(school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.BilledInParts)
            .Which.Records.Select(r => r.Id).Should().Contain(ids);
    }

    [Fact]
    public void One_learner_with_the_rest_of_the_grant_on_a_new_bill_is_no_double_claim()
    {
        TestSchool school = TestSchool.Clean();
        SplitInTwo(school, school.PlainBilled(TestSchool.Esc)[0], Centavos.FromPesos(4_000.25m));

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_raised_grant_with_the_difference_billed_under_the_first_instalment_is_no_double_claim()
    {
        TestSchool school = TestSchool.Clean();
        List<string> ids = [.. school.PlainBilled(TestSchool.Senior).Take(8)];
        Centavos raised = Centavos.FromPesos(20_000m);
        foreach (string id in ids)
        {
            VoucherBillingLine first = school.Lines.Single(l => l.LearnerId == id && l.Instalment == 1);
            VoucherBillingLine second = school.Lines.Single(l => l.LearnerId == id && l.Instalment == 2);
            Centavos half = new(raised.Value / 2);
            school.Lines.Add(second with { Id = first.Id + "-more", BillingId = "bill-more", Instalment = 1, Amount = half - first.Amount, Status = BillingLineStatus.Sent });
            school.Lines[school.Lines.IndexOf(second)] = second with { Amount = half };
            TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { Amount = raised });
            TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = raised });
            TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = Centavos.Zero });
        }

        school.Bills.Add(new BillingReceivable("bill-more", TestSchool.Senior, TestSchool.PapersCompleteOn, null, TestSchool.BilledOn.AddDays(20)));
        school.Summarise();

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_newcomer_with_half_a_grant_is_rightly_billed_for_the_second_half_only()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 2, 20));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        MakeANewcomer(school, id);

        school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_whole_year_billed_as_the_second_half_is_still_asked_about_for_a_learner_who_was_here_all_along()
    {
        TestSchool school = TwoCutOffSchool.Make(new DateOnly(2028, 2, 20));
        string id = school.PlainBilled(TestSchool.Senior)[0];
        MakeANewcomer(school, id);
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { AwardedOn = null, Amount = TestSchool.AmountFor(TestSchool.Senior, school.GradeOf(id)) });
        school.EditLines(id, l => l with { Amount = TestSchool.AmountFor(TestSchool.Senior, school.GradeOf(id)) });
        TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = TestSchool.AmountFor(TestSchool.Senior, school.GradeOf(id)) });
        school.EditEnrolment(id, e => e with { EnrolledOn = new DateOnly(2027, 5, 20) });
        school.Attend(id, 1);
        school.Summarise();

        Only(school, VoucherCodes.InstalmentWrong);
    }

    private static void MakeANewcomer(TestSchool school, string id)
    {
        school.EditEnrolment(id, e => e with { EnrolledOn = new DateOnly(2027, 11, 8) });
        TestSchool.Remove(school.Attendance, a => a.LearnerId == id);
        TestSchool.Remove(school.Lines, l => l.LearnerId == id && l.Instalment == 1);
        TestSchool.Remove(school.Payments, p => p.LearnerId == id);
        Centavos half = school.Line(id).Amount;
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => g with { Amount = half, AwardedOn = new DateOnly(2027, 11, 20) });
        TestSchool.Edit(school.Credits, c => c.LearnerId == id, c => c with { Amount = half });
        school.Summarise();
    }

    private static void SplitInTwo(TestSchool school, string id, Centavos rest)
    {
        VoucherBillingLine line = school.Line(id);
        school.Lines[school.Lines.IndexOf(line)] = line with { Amount = line.Amount - rest };
        school.Lines.Add(line with { Id = line.Id + "-rest", BillingId = "bill-esc-rest", Amount = rest });
        if (school.Bills.All(b => b.BillingId != "bill-esc-rest"))
        {
            school.Bills.Add(new BillingReceivable("bill-esc-rest", TestSchool.Esc, TestSchool.PapersCompleteOn, null, TestSchool.BilledOn.AddDays(20)));
        }

        school.Summarise();
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems).Replace("{", "(").Replace("}", ")"));
        return problems[0];
    }
}
