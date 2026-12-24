using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

public class IdentityCheckTests
{
    private readonly TestSchool _school = TestSchool.Clean();
    private readonly string _first;
    private readonly string _second;

    public IdentityCheckTests()
    {
        List<string> plain = _school.PlainBilled(TestSchool.Esc);
        _first = plain[4];
        _second = plain[9];
    }

    [Fact]
    public void Two_instalments_are_not_billed_twice_but_the_same_instalment_twice_is()
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[2];
        Codes().Should().BeEmpty();

        _school.EditLines(senior, l => l with { Instalment = 1 });

        Codes().Should().Equal(VoucherCodes.SameLearnerTwice);
    }

    [Fact]
    public void A_whole_year_line_beside_an_instalment_is_billed_twice()
    {
        string senior = _school.PlainBilled(TestSchool.Senior)[2];
        TestSchool.Edit(_school.Lines, l => l.LearnerId == senior && l.Instalment == 2, l => l with { Instalment = null });

        Codes().Should().Equal(VoucherCodes.SameLearnerTwice);
    }

    [Fact]
    public void A_line_from_last_year_is_not_a_second_billing()
    {
        _school.Lines.Add(_school.Line(_first) with { Id = "line-last-year", SchoolYear = TestSchool.LastYear, BillingId = "bill-last-year" });

        Codes().Should().BeEmpty();
    }

    [Theory]
    [InlineData("Ma. Halimbawa", "Maria Halimbawa", true)]
    [InlineData("Niño Jose", "NINO  JOSE", true)]
    [InlineData("Subok Jr.", "Subok", true)]
    [InlineData("Subok Jr.", "Subok II", false)]
    [InlineData("Subokan", "Subok", false)]
    public void A_probable_duplicate_is_told_by_name_as_people_type_it(string one, string other, bool isDuplicate)
    {
        Learner first = _school.Learner(_first);
        TestSchool.Edit(_school.Learners, l => l.Id == _first, l => l with { FirstName = one });
        TestSchool.Edit(_school.Learners, l => l.Id == _second, l => first with { Id = l.Id, Lrn = l.Lrn, FirstName = other, MiddleName = null });

        Codes().Should().Equal(isDuplicate ? [VoucherCodes.ProbableDuplicate] : []);
        _school.Problems().Should().OnlyContain(f => f.Severity == FindingSeverity.Warning);
    }

    [Theory]
    [InlineData("K.", null, true)]
    [InlineData("Iba", null, false)]
    [InlineData("K.", 1, false)]
    public void Another_middle_name_or_birth_date_makes_another_child(string middleName, int? daysLater, bool isDuplicate)
    {
        Learner first = _school.Learner(_first);
        TestSchool.Edit(_school.Learners, l => l.Id == _second, l => first with
        {
            Id = l.Id, Lrn = l.Lrn, MiddleName = middleName, BirthDate = first.BirthDate.AddDays(daysLater ?? 0),
        });

        Codes().Should().Equal(isDuplicate ? [VoucherCodes.ProbableDuplicate] : []);
    }

    [Fact]
    public void Two_records_of_one_child_give_one_error_even_when_the_second_has_no_enrolment_or_grant()
    {
        _school.Learners.Add(_school.Learner(_first) with { Id = "copy" });
        _school.Lines.Add(_school.Line(_first) with { Id = "line-copy", LearnerId = "copy", CertificateNumber = null });

        VoucherFinding finding = _school.Problems().Should().ContainSingle().Subject;

        finding.Code.Should().Be(VoucherCodes.SameLrn);
        finding.Severity.Should().Be(FindingSeverity.Error);
        finding.Evidence.Should().Contain("one child entered twice");
    }

    [Fact]
    public void Learners_who_share_a_filler_LRN_are_not_called_the_same_child()
    {
        foreach (string id in new[] { _first, _second })
        {
            TestSchool.Edit(_school.Learners, l => l.Id == id, l => l with { Lrn = "111111111111" });
            _school.EditLines(id, l => l with { Lrn = "111111111111" });
        }

        Codes().Should().Equal(VoucherCodes.LrnMalformed, VoucherCodes.LrnMalformed);
    }

    [Fact]
    public void Learners_who_are_not_billed_may_have_no_LRN()
    {
        string id = _school.PlainWithoutGrant()[0];
        TestSchool.Edit(_school.Learners, l => l.Id == id, l => l with { Lrn = null });

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void The_same_certificate_number_under_another_programme_is_another_certificate()
    {
        string elementary = _school.PlainBilled(TestSchool.Elementary)[3];
        string number = _school.Line(_first).CertificateNumber!;
        TestSchool.Edit(_school.Grants, g => g.LearnerId == elementary, g => g with { CertificateNumber = number });
        _school.EditLines(elementary, l => l with { CertificateNumber = number.ToLowerInvariant() });

        Codes().Should().BeEmpty();
    }

    [Fact]
    public void A_certificate_number_left_off_the_bill_is_only_a_warning()
    {
        _school.EditLines(_first, l => l with { CertificateNumber = " " });

        _school.Problems().Select(f => (f.Code, f.Severity)).Should().Equal((VoucherCodes.CertificateDiffers, FindingSeverity.Warning));
    }

    [Fact]
    public void Two_records_with_one_id_are_refused()
    {
        _school.Learners.Add(_school.Learner(_first));

        Action check = () => _school.Problems();

        check.Should().Throw<ArgumentException>().WithMessage($"*learner*{_first}*");
    }

    private List<string> Codes() => [.. _school.Problems().Select(f => f.Code)];
}
