using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Advice a clerk can follow to the letter without making a second mistake.</summary>
public class WhatToDoFirstTests
{
    [Fact]
    public void A_learner_whom_two_schools_billed_is_first_a_question_about_which_half()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Senior)[0];
        school.Transfers.Add(new TransferRecord("transfer-two", id, "school-b", TestSchool.Year, school.GradeOf(id), TestSchool.Senior, true));

        string action = Only(school, VoucherCodes.BilledByTwoSchools).Action;

        action.Should().StartWith("Ask the other school which part of the year it billed");
        action.Should().Contain("If both billed the same part");
    }

    [Theory]
    [InlineData("same name")]
    [InlineData("one letter")]
    public void A_second_record_of_a_billed_child_is_compared_before_it_is_put_on_the_bill(string how)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        GradeLevel grade = school.GradeOf(id);
        school.Learners.Add(school.Learner(id) with { Id = "learner-second", Lrn = "999912345678", LastName = school.Learner(id).LastName + (how == "one letter" ? "x" : string.Empty) });
        school.Enrol("learner-second", grade);
        school.Attend("learner-second", 1);
        school.FilePapers("learner-second");
        school.Grants.Add(new VoucherGrant("grant-second", "learner-second", TestSchool.Esc, TestSchool.Year, "CERT-SECOND", TestSchool.AmountFor(TestSchool.Esc, grade), GrantStatus.Active));
        school.Slots.Clear();
        school.AllotSlotsExactly();
        TestSchool.Edit(school.Slots, s => s.GradeLevel == grade, s => s with { Slots = s.Slots + 1 });

        VoucherFinding finding = Only(school, VoucherCodes.NotBilled);

        finding.Evidence.Should().Contain($"learner-second and {id}").And.Contain("may be one child");
        finding.Action.Should().StartWith("Compare the birth certificates").And.Contain("do not bill the child again");
        finding.Records.Should().Contain(r => r.Id == id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_grant_that_is_there_under_another_name_is_corrected_and_not_entered_again(bool isUnderAnotherProgramme)
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Grants, g => g.LearnerId == id, g => isUnderAnotherProgramme ? g with { ProgrammeId = TestSchool.Elementary } : g with { LearnerId = school.PlainWithoutGrant()[0] });

        VoucherFinding finding = Only(school, VoucherCodes.NoGrant);

        finding.Action.Should().Contain("correct").And.Contain($"grant-{TestSchool.Esc}-{id}").And.Contain("Do not enter a new grant");
        finding.Action.Should().NotContain("enter the grant.");
    }

    [Fact]
    public void The_instalment_number_is_said_to_be_on_the_bill()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Senior)[0];
        TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.Instalment == 2, l => l with { Instalment = 1 });
        Only(school, VoucherCodes.SameLearnerTwice).Action.Should().Contain("instalment number of each bill").And.NotContain("number of each line");

        TestSchool.Edit(school.Lines, l => l.LearnerId == id && l.BillingId.EndsWith("2"), l => l with { Instalment = 3 });
        Only(school, VoucherCodes.InstalmentWrong).Action.Should().Contain("instalment number on the bill");
    }

    [Fact]
    public void Programme_money_given_to_a_family_that_paid_nothing_is_not_called_a_wrong_sign()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        TestSchool.Edit(school.Charges, c => c.LearnerId == id, c => c with { FamilyPaid = Centavos.FromPesos(-9_000m) });

        VoucherFinding finding = Only(school, VoucherCodes.ChargesNotPossible);

        finding.Problem.Should().Contain("given back").And.Contain(id);
        finding.Evidence.Should().Contain("PHP 9,000.00");
        finding.Action.Should().StartWith("Look").And.Contain("the programme's money").And.NotContain("wrong sign");
    }

    [Fact]
    public void One_child_on_two_records_says_what_happens_to_the_grant_the_credit_and_the_money()
    {
        TestSchool school = TestSchool.Clean();
        string id = school.PlainBilled(TestSchool.Esc)[0];
        GradeLevel grade = school.GradeOf(id);
        school.Learners.Add(school.Learner(id) with { Id = "learner-second", Lrn = "999912345678" });
        school.Enrol("learner-second", grade);
        school.Attend("learner-second", 1);
        school.Charges.Add(school.Charges.Single(c => c.LearnerId == id) with { LearnerId = "learner-second" });
        school.AddGrant("learner-second", TestSchool.Esc, grade, TestSchool.AmountFor(TestSchool.Esc, grade));
        school.Pay("learner-second");
        school.Pay(id);
        school.Slots.Clear();
        school.AllotSlotsExactly();
        school.Summarise();

        VoucherFinding finding = Only(school, VoucherCodes.ProbableDuplicate);

        finding.Action.Should().StartWith("Compare the birth certificates").And.Contain("end the other grant").And.Contain("credit")
            .And.Contain($"PHP {TestSchool.AmountFor(TestSchool.Esc, grade)}").And.Contain("programme office");
    }

    private static VoucherFinding Only(TestSchool school, string code)
    {
        List<VoucherFinding> problems = school.Problems();
        problems.Select(f => f.Code).Should().Equal([code], PlantedMistakeTests.Messages(problems));
        return problems[0];
    }
}
