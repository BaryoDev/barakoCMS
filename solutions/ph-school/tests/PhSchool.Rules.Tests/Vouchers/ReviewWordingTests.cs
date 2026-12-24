using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>What the sentences say about numbers, papers and charges, because a wrong hint sends a person to the wrong paper.</summary>
public class ReviewWordingTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;
    private readonly string _other;

    public ReviewWordingTests()
    {
        List<string> billed = _school.PlainBilled(TestSchool.Esc);
        (_learner, _other) = (billed[0], billed[1]);
    }

    [Fact]
    public void Two_learners_with_each_others_LRN_are_told_so()
    {
        (string? mine, string? theirs) = (_school.Learner(_learner).Lrn, _school.Learner(_other).Lrn);
        _school.EditLines(_learner, l => l with { Lrn = theirs });
        _school.EditLines(_other, l => l with { Lrn = mine });

        VoucherFinding finding = Only(VoucherCodes.LrnSwapped);

        finding.Problem.Should().Be($"Learners {_learner} and {_other} are billed with each other's LRN.");
        finding.Evidence.Should().Contain($"of learner {_learner} carries the LRN that is on record for learner {_other}")
            .And.Contain($"of learner {_other} carries the LRN that is on record for learner {_learner}").And.NotContain("typed wrong");
    }

    [Fact]
    public void Three_learners_whose_LRNs_went_round_are_one_swap()
    {
        string third = _school.PlainBilled(TestSchool.Esc)[2];
        string[] ring = [_learner, _other, third];
        string?[] lrns = [.. ring.Select(id => _school.Learner(id).Lrn)];
        for (int i = 0; i < 3; i++)
        {
            _school.EditLines(ring[i], l => l with { Lrn = lrns[(i + 1) % 3] });
        }

        Only(VoucherCodes.LrnSwapped).Problem.Should().ContainAll(ring);
    }

    [Fact]
    public void A_learner_with_the_LRN_of_one_who_has_a_strange_number_is_not_a_swap()
    {
        string? theirs = _school.Learner(_other).Lrn;
        _school.EditLines(_learner, l => l with { Lrn = theirs });
        _school.EditLines(_other, l => l with { Lrn = "999911112222" });

        List<VoucherFinding> problems = _school.Problems();

        problems.Should().NotBeEmpty();
        problems.Select(f => f.Code).Should().NotContain(VoucherCodes.LrnSwapped);
        problems.SelectMany(f => f.Records).Select(r => r.Id).Should().Contain([_learner, _other]);
    }

    [Fact]
    public void An_LRN_of_another_billed_learner_names_that_learner()
    {
        _school.EditLines(_learner, l => l with { Lrn = _school.Learner(_other).Lrn });

        VoucherFinding finding = Only(VoucherCodes.SameLrn);

        finding.Evidence.Should().Contain($"of learner {_learner} carries the LRN that is on record for learner {_other}").And.NotContain("typed wrong");
    }

    [Fact]
    public void An_LRN_of_a_learner_who_is_not_billed_names_that_learner()
    {
        string unbilled = _school.PlainWithoutGrant()[0];
        _school.EditLines(_learner, l => l with { Lrn = _school.Learner(unbilled).Lrn });
        Only(VoucherCodes.LrnDiffers).Evidence.Should().Contain($"the LRN of learner {unbilled}");

        _school.EditLines(_learner, l => l with { Lrn = "999911112222" });
        Only(VoucherCodes.LrnDiffers).Evidence.Should().Contain("no other learner of the school has it");
    }

    [Fact]
    public void Two_programmes_with_a_grant_in_one_says_that_it_is_billed_in_two()
    {
        _school.AddGrant(_learner, TestSchool.Senior, _school.GradeOf(_learner), Centavos.FromPesos(17_500.50m), withLedgerAndPapers: false);
        TestSchool.Remove(_school.Grants, g => g.LearnerId == _learner && g.ProgrammeId == TestSchool.Senior);

        VoucherFinding finding = Only(VoucherCodes.NoGrant);

        finding.Problem.Should().Be($"Learner {_learner} is billed in two programmes, {TestSchool.Esc} and {TestSchool.Senior}, and has a grant only in {TestSchool.Esc}.");
        finding.Action.Should().Contain($"If the learner was awarded {TestSchool.Esc} only, keep that programme").And.Contain("goes back: PHP 8,750.25");
    }

    [Fact]
    public void Charges_that_point_at_no_fee_are_not_called_tuition_of_nothing()
    {
        Unlink(_learner);

        VoucherFinding finding = Only(VoucherCodes.ChargesNotLinked);

        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Problem.Should().Contain("not linked to a fee, so the tuition is not known");
        finding.Evidence.Should().Contain("PHP 28,000.00 of the charges is not linked to a fee").And.NotContain("PHP 0.00");
    }

    [Fact]
    public void Unlinked_charges_do_not_matter_where_the_subsidy_may_pay_every_fee()
    {
        Unlink(_learner);
        TestSchool.Edit(_school.Programmes, p => p.Id == TestSchool.Esc, p => p with { Ceiling = PolicyValue<SubsidyCeiling>.Known(SubsidyCeiling.TuitionAndOtherFees, p.Ceiling.Source) });

        _school.Problems().Should().BeEmpty();
    }

    [Fact]
    public void A_school_that_links_no_charge_is_told_once()
    {
        foreach (string id in _school.Charges.Select(c => c.LearnerId).ToList())
        {
            Unlink(id);
        }

        Only(VoucherCodes.ChargesNotLinked).Problem.Should().Contain("billed learners are not linked");
    }

    [Fact]
    public void Tuition_that_would_be_too_low_with_every_unlinked_charge_added_is_still_an_error()
    {
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with
        {
            Tuition = Centavos.FromPesos(5_000m), NotLinkedToAFee = Centavos.FromPesos(1_000m), OtherFees = Centavos.FromPesos(20_000m), FamilyPaid = Centavos.Zero,
        });

        Only(VoucherCodes.AboveCharges).Severity.Should().Be(FindingSeverity.Error);
    }

    [Fact]
    public void A_paper_that_came_after_the_bill_said_complete_is_named_with_both_days()
    {
        GiveOn("signed-grant-form", new DateOnly(2027, 10, 5));

        VoucherFinding finding = Only(VoucherCodes.PaperAfterBill);

        finding.Problem.Should().Contain("Bill bill-esc");
        finding.Evidence.Should().Contain("2027-10-04").And.Contain($"{_learner}: signed grant form on 2027-10-05");
    }

    [Fact]
    public void A_paper_without_a_day_or_with_an_earlier_copy_is_not_judged()
    {
        GiveOn("signed-grant-form", null);
        _school.Problems().Should().BeEmpty();

        GiveOn("signed-grant-form", new DateOnly(2027, 10, 5));
        _school.Documents.Add(new DocumentOnFile(_learner, "signed-grant-form", TestSchool.Year, TestSchool.FirstDay));
        _school.Problems().Should().BeEmpty();

        _school.Documents.RemoveAll(d => d.LearnerId == _learner && d.ReceivedOn == TestSchool.FirstDay && d.Kind == "signed-grant-form");
        _school.Problems().Should().ContainSingle();
        _school.Documents.Add(new DocumentOnFile(_learner, "signed-grant-form", TestSchool.Year));
        _school.Problems().Should().BeEmpty("nobody knows when the other copy came");
    }

    [Fact]
    public void A_paper_that_came_in_today_is_not_one_that_is_still_to_come()
    {
        _school.Documents.Add(new DocumentOnFile(_learner, "sample-other-paper", TestSchool.Year, _school.AsOf));
        _school.Problems().Should().BeEmpty();

        _school.Documents.Add(new DocumentOnFile(_learner, "sample-other-paper", TestSchool.Year, _school.AsOf.AddDays(1)));
        Only(VoucherCodes.DateNotPossible);
    }

    [Fact]
    public void A_paper_after_the_cut_off_and_before_the_bill_was_complete_is_a_note_that_claims_no_rule()
    {
        VoucherFinding finding = VoucherCheck.Run(_school.ToRecords()).First(f => f.Code == VoucherCodes.PaperAfterCutOff);

        finding.Severity.Should().Be(FindingSeverity.Info);
        finding.Evidence.Should().Contain("No official text that was read here says");
    }

    [Fact]
    public void No_sentence_says_billing_before_the_label_of_a_bill()
    {
        TestSchool.Edit(_school.Summary, s => s.BillingId == "bill-esc", s => s with { Total = s.Total + new Centavos(1) });
        _school.Summary.RemoveAll(s => s.BillingId == "bill-elementary-voucher");

        List<string> sentences = [.. VoucherCheck.Run(_school.ToRecords()).Select(f => f.Message).Where(m => m.Contains("bill-"))];

        sentences.Should().HaveCountGreaterThan(3);
        sentences.Should().NotContain(m => m.Contains("illing bill-") || m.Contains("illing(s) bill-"));
    }

    private void Unlink(string id) =>
        TestSchool.Edit(_school.Charges, c => c.LearnerId == id, c => c with { Tuition = Centavos.Zero, NotLinkedToAFee = c.Tuition });

    private void GiveOn(string kind, DateOnly? day) =>
        TestSchool.Edit(_school.Documents, d => d.LearnerId == _learner && d.Kind == kind, d => d with { ReceivedOn = day });

    private VoucherFinding Only(string code)
    {
        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(code);
        return finding;
    }
}
