using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>What other schools' records, and last year's, say about a grant used here.</summary>
public class TransferCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _learner;
    private readonly GradeLevel _grade;

    public TransferCheckTests()
    {
        _learner = _school.PlainBilled(TestSchool.Esc)[7];
        _grade = _school.GradeOf(_learner);
    }

    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public void Billing_by_another_school_is_found_whatever_the_other_records_are_called(string thisYear, string lastYear)
    {
        AddTransfer(thisYear, TestSchool.Year, TestSchool.Esc, billedThere: true);
        AddTransfer(lastYear, TestSchool.LastYear, TestSchool.Esc, billedThere: true);

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;
        finding.Code.Should().Be(VoucherCodes.BilledByTwoSchools);
        finding.Records.Should().Contain(new RecordRef(RecordKind.TransferRecord, thisYear)).And.NotContain(new RecordRef(RecordKind.TransferRecord, lastYear));
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(TestSchool.Senior, true, true)]
    [InlineData("other-aid", true, false)]
    [InlineData(null, false, false)]
    public void Another_school_billing_an_unnamed_or_excluded_programme_counts(string? programme, bool billedThere, bool isFound)
    {
        AddTransfer("t", TestSchool.Year, programme, billedThere);

        Codes().Should().Equal(isFound ? [VoucherCodes.BilledByTwoSchools] : []);
    }

    [Fact]
    public void A_record_that_does_not_say_is_a_question_beside_one_that_says_no()
    {
        AddTransfer("a-silent", TestSchool.Year, null, null);
        AddTransfer("b-says-no", TestSchool.Year, TestSchool.Esc, false);

        Codes().Should().BeEmpty();
        VoucherCheck.Run(_school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.InputMissing)
            .Which.Records.Should().Contain(new RecordRef(RecordKind.TransferRecord, "a-silent"));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_grantee_the_other_school_billed_is_rightly_left_off_here(bool billedThere, bool isReported)
    {
        TestSchool.Remove(_school.Lines, l => l.LearnerId == _learner);
        _school.Summarise();
        AddTransfer("t", TestSchool.Year, TestSchool.Esc, billedThere);

        Codes().Should().Equal(isReported ? [VoucherCodes.NotBilled] : []);
    }

    [Theory]
    [InlineData(EnrolmentStatus.Dropped, "2026-06-24")]
    [InlineData(EnrolmentStatus.TransferredOut, null)]
    public void Leaving_the_same_grade_during_last_year_is_a_question_and_not_a_repeat(EnrolmentStatus status, string? leftOn)
    {
        TestSchool.Edit(_school.Enrolments, e => e.LearnerId == _learner && e.SchoolYear == TestSchool.LastYear, e => e with
        {
            GradeLevel = _grade, Status = status, LeftOn = leftOn is null ? null : DateOnly.Parse(leftOn),
        });

        Codes().Should().BeEmpty();
        VoucherCheck.Run(_school.ToRecords()).Should().ContainSingle(f => f.Code == VoucherCodes.LeftSameGradeLastYear);
    }

    [Fact]
    public void Finishing_the_same_grade_last_year_is_a_repeat_even_after_leaving_and_coming_back()
    {
        TestSchool.Edit(_school.Enrolments, e => e.LearnerId == _learner && e.SchoolYear == TestSchool.LastYear, e => e with { GradeLevel = _grade });
        _school.Enrolments.Add(new Enrolment("left-first", _learner, TestSchool.LastYear, _grade, null, EnrolmentStatus.Dropped, new DateOnly(2026, 5, 1), new DateOnly(2026, 5, 9)));

        Codes().Should().Equal(VoucherCodes.Repeater);
    }

    [Fact]
    public void An_elementary_line_with_last_years_date_typed_on_it_is_one_finding()
    {
        string elementary = _school.PlainBilled(TestSchool.Elementary)[6];
        _school.EditLines(elementary, l => l with { SchoolYear = TestSchool.LastYear });

        Codes().Should().Equal(VoucherCodes.BeforeProgrammeBegan);
    }

    [Theory]
    [InlineData(2025, 2026)]
    [InlineData(2026, 2025)]
    public void The_first_year_of_a_programme_comes_from_the_table_of_the_year_being_checked(int firstListed, int secondListed)
    {
        VoucherProgramme now = _school.Programmes.Single(p => p.Id == TestSchool.Elementary);
        foreach (int year in new[] { firstListed, secondListed })
        {
            _school.Programmes.Insert(0, now with { SchoolYear = new SchoolYear(year), FirstSchoolYear = PolicyValue<SchoolYear>.Known(new SchoolYear(year), now.FirstSchoolYear.Source) });
        }

        _school.Lines.Add(_school.Line(_school.PlainBilled(TestSchool.Elementary)[0]) with { Id = "early", SchoolYear = TestSchool.LastYear, BillingId = "bill-old" });

        Codes().Should().Equal(VoucherCodes.BeforeProgrammeBegan);
    }

    [Fact]
    public void When_the_table_has_no_programme_for_the_year_the_latest_one_answers()
    {
        VoucherProgramme now = _school.Programmes.Single(p => p.Id == TestSchool.Elementary);
        _school.Programmes.Remove(now);
        foreach (int year in new[] { 2024, 2026, 2025 })
        {
            _school.Programmes.Add(now with { SchoolYear = new SchoolYear(year), FirstSchoolYear = PolicyValue<SchoolYear>.Known(new SchoolYear(year == 2026 ? 2027 : 2024), now.FirstSchoolYear.Source) });
        }

        _school.Lines.Add(_school.Line(_school.PlainBilled(TestSchool.Elementary)[0]) with { Id = "early", SchoolYear = TestSchool.LastYear, BillingId = "bill-old" });

        Codes().Should().Equal(VoucherCodes.BeforeProgrammeBegan);
    }

    private void AddTransfer(string id, SchoolYear year, string? programme, bool? billedThere) =>
        _school.Transfers.Add(new TransferRecord(id, _learner, "school-b", year, new GradeLevel(_grade.Value - (year == TestSchool.Year ? 0 : 1)), programme, billedThere));

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
