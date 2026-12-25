using System.Diagnostics;
using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// A list brought in from elsewhere often has one value filled in for everybody. That is one mistake, and comparing
/// every learner with every other one because of it once took more memory than the server has.
/// </summary>
public class PlaceholderTests
{
    private const int Billed = 2_500;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private static readonly DateOnly FilledIn = new(2015, 1, 1);

    [Theory]
    [InlineData("one first name and birth date")]
    [InlineData("one first name, middle name and birth date")]
    [InlineData("one birth date")]
    [InlineData("one first name and two birth dates")]
    [InlineData("one first name and birth date, half not billed")]
    [InlineData("one name and birth date, half not billed")]
    [InlineData("one name and birth date, nobody enrolled")]
    [InlineData("one name and birth date, nobody attended")]
    [InlineData("one name and birth date, grants on other records")]
    [InlineData("one learner on every line")]
    [InlineData("one certificate number, grants on other records")]
    [InlineData("one certificate number, half not billed")]
    [InlineData("one LRN on the learner records, half not billed")]
    [InlineData("one bill for each learner, with its day")]
    [InlineData("one bill for each learner, made before the cut-off")]
    public void One_value_filled_in_for_everybody_is_checked_in_seconds(string what)
    {
        VoucherRecords records = Change(TestSchool.Clean((Billed * 3 / 2) + 50).ToRecords(), what);
        records.BillingLines.Should().HaveCountGreaterThan(Billed / 2);

        Stopwatch watch = Stopwatch.StartNew();
        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(records);
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(Bound, what);
        findings.Count.Should().BeLessThan(Billed * 4, what);
        findings.Sum(f => f.Records.Count).Should().BeLessThan(Billed * 40, what);
    }

    [Theory]
    [InlineData("one first name and birth date", "first name")]
    [InlineData("one birth date", null)]
    public void One_birth_date_for_everybody_is_one_finding_and_no_pair(string what, string? nameOfAll)
    {
        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(Change(TestSchool.Clean(300).ToRecords(), what));

        VoucherFinding finding = findings.Should().ContainSingle(f => f.Code == VoucherCodes.ManyBornOnOneDay).Subject;
        finding.Severity.Should().Be(FindingSeverity.Warning);
        finding.Problem.Should().StartWith(findings.Where(f => f.Code == VoucherCodes.ManyBornOnOneDay).SelectMany(f => f.Records).Count(r => r.Kind == RecordKind.Learner).ToString());
        finding.Evidence.Contains("the same first name").Should().Be(nameOfAll is not null);
        finding.Evidence.Should().Contain("filled in for all").And.NotContain("2015");
        finding.Action.Should().Contain("correct the birth dates").And.Contain("first");
        findings.Should().NotContain(f => f.Code == VoucherCodes.MaybeSameChild || f.Code == VoucherCodes.BirthDateNotPossible);
    }

    [Theory]
    [InlineData(10, 45)]
    [InlineData(11, 0)]
    public void A_small_group_is_still_compared_in_pairs(int learners, int pairs)
    {
        TestSchool school = TestSchool.Clean(60);
        List<string> group = [.. school.PlainBilled(TestSchool.Esc).Concat(school.PlainBilled(TestSchool.Senior)).Concat(school.PlainBilled(TestSchool.Elementary)).Take(learners)];
        group.Should().HaveCount(learners);
        TestSchool.Edit(school.Learners, l => group.Contains(l.Id), l => l with { FirstName = "Subok", MiddleName = "Gawa", Sex = Sex.Male, BirthDate = FilledIn });

        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(school.ToRecords());

        findings.Count(f => f.Code == VoucherCodes.MaybeSameChild).Should().Be(pairs);
        findings.Count(f => f.Code == VoucherCodes.ManyBornOnOneDay).Should().Be(pairs == 0 ? 1 : 0);
    }

    private static VoucherRecords Change(VoucherRecords r, string what)
    {
        HashSet<string> half = [.. r.BillingLines.Select(l => l.LearnerId).Distinct().Where((_, i) => i % 2 == 0)];
        VoucherRecords Half(VoucherRecords x) => x with { BillingLines = [.. x.BillingLines.Where(l => half.Contains(l.LearnerId))], BillingSummary = [] };
        VoucherRecords People(Func<Learner, int, Learner> change) => r with { Learners = [.. r.Learners.Select(change)] };
        VoucherRecords oneName = People((l, _) => l with { LastName = "Kunwari", FirstName = "Subok", MiddleName = "Gawa", BirthDate = FilledIn });
        VoucherRecords Elsewhere(VoucherRecords x) => x with
        {
            Learners = [.. x.Learners, .. x.Learners.Select(l => l with { Id = "x" + l.Id, Lrn = null })],
            Grants = [.. x.Grants.Select(g => g with { LearnerId = "x" + g.LearnerId })],
            SubsidyCredits = [],
        };
        VoucherRecords oneCertificate = r with { Grants = [.. r.Grants.Select(g => g with { CertificateNumber = "WALA" })], BillingLines = [.. r.BillingLines.Select(l => l with { CertificateNumber = "WALA" })] };
        return what switch
        {
            "one first name and birth date" => People((l, _) => l with { FirstName = "Subok", MiddleName = null, BirthDate = FilledIn }),
            "one first name, middle name and birth date" => People((l, _) => l with { FirstName = "Subok", MiddleName = "Gawa", BirthDate = FilledIn }),
            "one birth date" => People((l, _) => l with { BirthDate = FilledIn }),
            "one first name and two birth dates" => People((l, i) => l with { FirstName = "Subok", MiddleName = "Gawa", BirthDate = FilledIn.AddYears(i % 2) }),
            "one first name and birth date, half not billed" => Half(People((l, _) => l with { FirstName = "Subok", MiddleName = "Gawa", BirthDate = FilledIn })),
            "one name and birth date, half not billed" => Half(oneName),
            "one name and birth date, nobody enrolled" => oneName with { Enrolments = [] },
            "one name and birth date, nobody attended" => oneName with { Attendance = [.. r.Attendance!.Select(a => a with { DaysPresent = 0 })] },
            "one name and birth date, grants on other records" => Elsewhere(oneName),
            "one learner on every line" => r with { BillingLines = [.. r.BillingLines.Select(l => l with { LearnerId = r.BillingLines[0].LearnerId })] },
            "one certificate number, grants on other records" => Elsewhere(oneCertificate),
            "one certificate number, half not billed" => Half(oneCertificate),
            "one LRN on the learner records, half not billed" => Half(People((l, _) => l with { Lrn = "999912345678" })),
            "one bill for each learner, with its day" => OneBillForEach(r, TestSchool.BilledOn),
            _ => OneBillForEach(r, null),
        };
    }

    private static VoucherRecords OneBillForEach(VoucherRecords r, DateOnly? billedOn) => r with
    {
        BillingLines = [.. r.BillingLines.Select(l => l with { BillingId = "b" + l.Id })],
        BillingSummary = [],
        Receivables = [.. r.BillingLines.Select((l, i) => new BillingReceivable("b" + l.Id, l.ProgrammeId, TestSchool.PapersCompleteOn, null, billedOn ?? TestSchool.CutOff.AddDays(-1 - (i % 60))))],
    };
}
