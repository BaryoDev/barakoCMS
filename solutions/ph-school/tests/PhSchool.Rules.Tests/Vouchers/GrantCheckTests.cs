using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class GrantCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;

    public GrantCheckTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[7];
    }

    [Fact]
    public void A_grant_from_last_year_does_not_cover_this_year()
    {
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { SchoolYear = TestSchool.LastYear });

        Codes().Should().Equal(VoucherCodes.NoGrant);
    }

    [Fact]
    public void A_line_on_the_wrong_learner_names_the_grant_it_belongs_to_and_is_one_finding()
    {
        string wrong = _school.PlainWithoutGrant().First(x => _school.GradeOf(x) == _school.GradeOf(_learner));
        _school.EditLines(_learner, l => l with { LearnerId = wrong, Lrn = _school.Learner(wrong).Lrn });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.NoGrant);
        finding.Evidence.Should().Contain($"grant-esc-{_learner}");
    }

    [Theory]
    [InlineData("2027-09-30", null)]
    [InlineData("2027-09-29", FindingSeverity.Error)]
    [InlineData("2027-04-01", FindingSeverity.Error)]
    [InlineData(null, FindingSeverity.Warning)]
    public void A_grant_that_ended_matters_only_when_it_ended_before_the_cut_off(string? endedOn, FindingSeverity? expected)
    {
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with
        {
            Status = GrantStatus.Ended,
            EndedOn = endedOn is null ? null : DateOnly.Parse(endedOn),
        });

        _school.Problems().Select(f => (f.Code, (FindingSeverity?)f.Severity)).Should().Equal(expected is null ? [] : [(VoucherCodes.GrantEnded, expected)]);
    }

    [Fact]
    public void Two_programmes_that_do_not_exclude_each_other_are_fine_for_one_learner()
    {
        GradeLevel grade = _school.GradeOf(_learner);
        _school.Programmes.Add(_school.Programmes.Single(p => p.Id == TestSchool.Esc) with
        {
            Id = "city-aid",
            MayNotCombineWith = PolicyValue<IReadOnlyList<string>>.Known([], _school.Programmes[0].Grades.Source),
            PublishedAmounts = PolicyValue<IReadOnlyList<PublishedAmount>>.Unknown("Not read."),
        });
        _school.AddGrant(_learner, "city-aid", grade, Centavos.FromPesos(1_000m));
        _school.Summarise();
        TestSchool.Edit(_school.Charges, c => c.LearnerId == _learner, c => c with { FamilyPaid = Centavos.Zero });
        Codes().Should().BeEmpty();

        _school.EditProgramme("city-aid", p => p with
        {
            MayNotCombineWith = PolicyValue<IReadOnlyList<string>>.Known([TestSchool.Esc], _school.Programmes[0].Grades.Source),
        });
        Codes().Should().Equal(VoucherCodes.TwoProgrammes);
    }

    [Fact]
    public void A_second_grant_that_is_rightly_not_billed_is_not_money_left_behind()
    {
        GradeLevel grade = _school.GradeOf(_learner);
        _school.AddGrant(_learner, TestSchool.Senior, grade, Centavos.FromPesos(17_500.50m), withLedgerAndPapers: false);
        TestSchool.Remove(_school.Lines, l => l.LearnerId == _learner && l.ProgrammeId == TestSchool.Senior);

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_junior_high_grantee_who_moves_up_to_the_senior_high_voucher_is_not_a_transferee()
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[1];
        _school.EditProgramme(TestSchool.Senior, p => p with { TransfereeMayContinue = PolicyValue<bool>.Known(false, p.Grades.Source) });
        _school.Transfers.Add(new TransferRecord("transfer-up", senior, "school-b", TestSchool.LastYear, new GradeLevel(10), TestSchool.Esc, true));
        Codes().Should().BeEmpty();

        _school.Transfers.Add(new TransferRecord("transfer-voucher", senior, "school-c", TestSchool.LastYear, new GradeLevel(10), TestSchool.Senior, true));
        Codes().Should().Equal(VoucherCodes.Transferee);
    }

    [Fact]
    public void A_learner_who_repeated_at_the_last_school_is_a_repeater_here()
    {
        TestSchool.Remove(_school.Enrolments, e => e.LearnerId == _learner && e.SchoolYear == TestSchool.LastYear);
        _school.Transfers.Add(new TransferRecord("transfer-r", _learner, "school-b", TestSchool.LastYear, _school.GradeOf(_learner), null, null));

        Codes().Should().Equal(VoucherCodes.Repeater);
    }

    [Fact]
    public void A_grant_held_since_before_the_new_law_is_not_flagged_for_that()
    {
        TestSchool.Edit(_school.Grants, g => g.Id == $"grant-esc-{_learner}", g => g with { Id = "grant-this-year" });
        _school.Grants.Add(_school.Grants.Single(g => g.Id == "grant-this-year") with { Id = "grant-last-year", SchoolYear = TestSchool.LastYear });
        _school.Lines.Add(_school.Line(_learner) with { Id = "line-last-year", SchoolYear = TestSchool.LastYear, BillingId = "bill-last-year" });

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void Elementary_lines_before_the_first_school_year_are_one_error_from_the_law()
    {
        foreach (string id in _school.PlainBilled(TestSchool.Elementary).Take(3))
        {
            _school.Lines.Add(_school.Line(id) with { Id = "early-" + id, SchoolYear = TestSchool.LastYear });
        }

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.BeforeProgrammeBegan);
        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Rule.Should().Be(Ra12327.StartAndContinuing);
        finding.Records.Where(r => r.Kind == RecordKind.BillingLine).Should().HaveCount(3);
    }

    [Fact]
    public void A_paper_nobody_has_is_one_warning_and_a_paper_some_lack_is_one_each()
    {
        TestSchool.Remove(_school.Documents, d => d.Kind == "signed-grant-form" && _school.Grants.Any(g => g.LearnerId == d.LearnerId && g.ProgrammeId == TestSchool.Esc));
        TestSchool.Remove(_school.Documents, d => d.LearnerId == _learner && d.Kind == "proof-of-citizenship");

        List<VoucherFinding> problems = _school.Problems();

        problems.Select(f => f.Code).Should().Equal(VoucherCodes.DocumentsMissing, VoucherCodes.DocumentsMissing);
        problems.Should().ContainSingle(f => f.Records.Contains(new RecordRef(RecordKind.Programme, TestSchool.Esc)));
        problems.Should().ContainSingle(f => f.Problem.Contains(_learner) && f.Rule == Ra12327.WhoMayReceive);
    }

    [Theory]
    [InlineData("a-grant", "b-grant")]
    [InlineData("b-grant", "a-grant")]
    public void Of_two_active_grants_the_one_the_bill_agrees_with_is_used(string right, string other)
    {
        TestSchool.Edit(_school.Grants, g => g.LearnerId == _learner, g => g with { Id = right });
        _school.Grants.Add(_school.Grants.Single(g => g.Id == right) with { Id = other, Amount = Centavos.FromPesos(1m) });

        Codes().Should().Equal(VoucherCodes.TwoGrants);
    }

    [Fact]
    public void Kindergarten_entrants_are_not_asked_for_last_years_report_card_and_grade_one_is()
    {
        _school.EditProgramme(TestSchool.Elementary, p => p with { RequiredDocuments = VoucherProgrammeTable.For2027().Single(x => x.Id == p.Id).RequiredDocuments });
        foreach (int grade in new[] { 0, 1 })
        {
            string id = _school.PlainBilled(TestSchool.Elementary).First(x => _school.GradeOf(x).Value == grade);
            TestSchool.Remove(_school.Documents, d => d.LearnerId == id && d.Kind == "previous-report-card");
            Codes().Should().Equal(grade == 0 ? [] : [VoucherCodes.DocumentsMissing]);
        }
    }

    [Fact]
    public void A_paper_every_learner_who_needs_it_lacks_is_one_warning_though_kindergarten_is_excused()
    {
        HashSet<string> elementary = [.. _school.Grants.Where(g => g.ProgrammeId == TestSchool.Elementary).Select(g => g.LearnerId)];
        TestSchool.Remove(_school.Documents, d => elementary.Contains(d.LearnerId) && d.Kind == "previous-report-card");

        Codes().Should().Equal(VoucherCodes.DocumentsMissing);
    }

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
