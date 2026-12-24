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

    [Theory]
    [InlineData(0, BillingLineStatus.Draft, false)]
    [InlineData(0, BillingLineStatus.Sent, false)]
    [InlineData(-1, BillingLineStatus.Draft, true)]
    public void A_credit_for_the_instalment_that_was_paid_is_enough_while_the_other_is_not(int extraCentavos, BillingLineStatus other, bool isReported)
    {
        TestSchool.Edit(_school.Lines, l => l.LearnerId == _senior && l.Instalment == 2, l => l with { Status = other });
        Centavos paid = _school.Lines.Single(l => l.LearnerId == _senior && l.Instalment == 1).Amount;
        TestSchool.Edit(_school.Credits, c => c.LearnerId == _senior, c => c with { Amount = paid + new Centavos(extraCentavos) });

        Codes().Should().Equal(isReported ? [VoucherCodes.CreditDiffers] : []);
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(2, 1, false)]
    [InlineData(0, 1, true)]
    [InlineData(1, 3, true)]
    public void An_instalment_number_must_be_one_the_programme_has(int first, int second, bool isReported)
    {
        TestSchool.Edit(_school.Lines, l => l.LearnerId == _senior, l => l with { Instalment = l.Instalment == 1 ? first : second == 0 ? 2 : second });

        Codes().Should().Equal(isReported ? [VoucherCodes.InstalmentWrong] : []);
    }

    [Fact]
    public void An_unknown_number_of_instalments_is_said_even_when_the_amounts_agree()
    {
        _school.EditProgramme(TestSchool.Senior, p => p with { InstalmentsPerYear = PolicyValue<int>.Unknown("Not read.") });

        Codes().Should().BeEmpty();
        VoucherCheck.Run(_school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.RuleUnknown && f.Problem.Contains("instalments"));
    }

    [Fact]
    public void A_whole_year_line_without_an_instalment_number_is_fine()
    {
        Centavos all = _school.Grants.Single(g => g.LearnerId == _senior).Amount;
        TestSchool.Remove(_school.Lines, l => l.LearnerId == _senior && l.Instalment == 2);
        _school.EditLines(_senior, l => l with { Instalment = null, Amount = all });
        _school.Pay(_senior);
        _school.Summarise();

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_line_below_zero_or_a_grant_of_nothing_is_not_possible()
    {
        TestSchool.Edit(_school.Lines, l => l.LearnerId == _senior && l.Instalment == 2, l => l with { Amount = Centavos.FromPesos(-10m) });
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { Amount = Centavos.Zero });
        TestSchool.Edit(_school.Credits, c => c.LearnerId == _learner, c => c with { Amount = Centavos.Zero });
        _school.EditLines(_learner, l => l with { Amount = Centavos.Zero });
        _school.Summarise();

        _school.Problems().Select(f => (f.Code, f.Severity)).Should().Equal(
            (VoucherCodes.AmountNotPossible, FindingSeverity.Warning), (VoucherCodes.AmountNotPossible, FindingSeverity.Warning));
    }

    [Fact]
    public void A_second_funder_is_fine_up_to_the_last_centavo_charged()
    {
        LearnerCharges own = _school.Charges.Single(c => c.LearnerId == _learner);
        Centavos room = own.Tuition + own.OtherFees - own.Discounts - _school.Line(_learner).Amount;
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = Centavos.Zero });
        _school.Grants.Add(new VoucherGrant("grant-city", _learner, "city-aid", TestSchool.Year, null, room, GrantStatus.Active));
        _school.Credits.Add(new SubsidyCredit("credit-city", _learner, "city-aid", TestSchool.Year, room));
        Codes().Should().BeEmpty();

        TestSchool.Edit(_school.Credits, c => c.Id == "credit-city", c => c with { Amount = room + new Centavos(1) });
        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.AboveCharges);
        finding.Records.Should().Contain(new RecordRef(RecordKind.SubsidyCredit, "credit-city"));
    }

    [Fact]
    public void Two_funders_credited_above_the_charges_are_reported_before_any_bill()
    {
        string id = _school.PlainWithoutGrant()[3];
        foreach (string programme in new[] { "city-aid", "parish-aid" })
        {
            _school.Grants.Add(new VoucherGrant("grant-" + programme, id, programme, TestSchool.Year, null, Centavos.FromPesos(20_000m), GrantStatus.Active));
            _school.Credits.Add(new SubsidyCredit("credit-" + programme, id, programme, TestSchool.Year, Centavos.FromPesos(20_000m)));
        }

        Codes().Should().Equal(VoucherCodes.AboveCharges);
    }

    [Fact]
    public void Charges_below_zero_are_reported_instead_of_what_they_hide()
    {
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = Centavos.FromPesos(-5_000m) });

        Codes().Should().Equal(VoucherCodes.ChargesNotPossible);
    }

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
