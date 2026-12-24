using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class MoneyCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;
    private readonly string _senior;

    public MoneyCheckTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[6];
        _senior = _school.PlainBilled(TestSchool.Senior)[4];
    }

    [Fact]
    public void One_instalment_of_two_is_not_billed_too_little_but_both_short_by_a_centavo_are()
    {
        TestSchool.Remove(_school.Lines, l => l.LearnerId == _senior && l.Instalment == 2);
        _school.Summarise();
        Codes().Should().BeEmpty();

        TestSchool half = TestSchool.Clean();
        TestSchool.Edit(half.Lines, l => l.LearnerId == _senior && l.Instalment == 2, l => l with { Amount = l.Amount - new Centavos(1) });
        half.Problems().Select(f => f.Code).Should().Equal(VoucherCodes.AmountDiffers);
    }

    [Fact]
    public void Any_published_amount_for_the_grade_is_accepted()
    {
        Centavos other = Centavos.FromPesos(20_000m);
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { Amount = other });
        TestSchool.Edit(_school.Credits, c => c.LearnerId == _learner, c => c with { Amount = other });
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = Centavos.Zero });
        _school.EditLines(_learner, l => l with { Amount = other });
        _school.Summarise();

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void Paying_exactly_what_was_charged_is_fine_and_one_centavo_more_is_reported()
    {
        LearnerCharges own = _school.Charges.Single(c => c.LearnerId == _learner);
        Centavos exact = own.Tuition + own.OtherFees - own.Discounts - _school.Line(_learner).Amount;
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = exact });
        Codes().Should().BeEmpty();

        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = exact + new Centavos(1) });
        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.AboveCharges);
        finding.Evidence.Should().Contain("The excess is PHP 0.01.");
    }

    [Fact]
    public void A_subsidy_nobody_has_been_credited_with_is_one_finding()
    {
        TestSchool.Remove(_school.Credits, c => c.ProgrammeId == TestSchool.Esc);

        Codes().Should().Equal(VoucherCodes.NeverCredited);
    }

    [Fact]
    public void A_draft_bill_does_not_need_a_credit_yet()
    {
        TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner);
        _school.EditLines(_learner, l => l with { Status = BillingLineStatus.Draft });
        Codes().Should().BeEmpty();

        _school.EditLines(_learner, l => l with { Status = BillingLineStatus.Sent });
        Codes().Should().Equal(VoucherCodes.NeverCredited);
    }

    [Fact]
    public void A_family_charged_in_full_because_the_subsidy_was_not_credited_is_one_finding()
    {
        TestSchool.Remove(_school.Credits, c => c.LearnerId == _learner);
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = c.Tuition + c.OtherFees - c.Discounts });

        Codes().Should().Equal(VoucherCodes.NeverCredited);
    }

    [Fact]
    public void A_credit_that_was_reversed_is_no_credit_out_of_nowhere()
    {
        string id = _school.PlainWithoutGrant()[2];
        SubsidyCredit credit = new("stray", id, TestSchool.Esc, TestSchool.Year, Centavos.FromPesos(500m));
        _school.Credits.Add(credit);
        Codes().Should().Equal(VoucherCodes.CreditWithoutGrant);

        _school.Credits.Add(credit with { Id = "stray-reversed", Amount = -credit.Amount });
        Codes().Should().BeEmpty();
    }

    [Fact]
    public void Billing_one_instalment_while_the_whole_year_is_credited_is_normal()
    {
        TestSchool.Remove(_school.Lines, l => l.ProgrammeId == TestSchool.Senior && l.Instalment == 2);
        _school.Summarise();

        Codes().Should().BeEmpty();
    }

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
