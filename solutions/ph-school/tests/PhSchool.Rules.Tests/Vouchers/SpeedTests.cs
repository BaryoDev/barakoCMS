using System.Diagnostics;
using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>
/// A big school with one big mistake. Each case takes a few seconds, more on a busy machine. The bound is there for
/// work that grows with the square, which takes minutes.
/// </summary>
public class SpeedTests
{
    private const int Learners = 4_500;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("clean", 0)]
    [InlineData("nobody enrolled", 3_000)]
    [InlineData("no grants", 3_000)]
    [InlineData("grants under a programme that is not billed", 3_000)]
    [InlineData("grants on other learners", 3_000)]
    [InlineData("everyone has one name and birth date", 1)]
    [InlineData("everyone has one LRN", 1)]
    [InlineData("everyone billed twice", 3_000)]
    [InlineData("one bill for each learner", 0)]
    [InlineData("nobody billed in one programme but credited", 0)]
    public void Three_thousand_billed_learners_are_checked_in_seconds(string what, int leastFindings)
    {
        VoucherRecords records = Change(TestSchool.Clean(Learners).ToRecords(), what);
        records.BillingLines.Select(l => l.LearnerId).Distinct().Should().HaveCountGreaterThan(1_000);

        Stopwatch watch = Stopwatch.StartNew();
        IReadOnlyList<VoucherFinding> findings = VoucherCheck.Run(records);
        watch.Stop();

        findings.Count(f => f.Severity != FindingSeverity.Info).Should().BeGreaterThanOrEqualTo(leastFindings - 20);
        watch.Elapsed.Should().BeLessThan(Bound, what);
    }

    private static VoucherRecords Change(VoucherRecords r, string what) => what switch
    {
        "nobody enrolled" => r with { Enrolments = [] },
        "no grants" => r with { Grants = [], SubsidyCredits = [] },
        "grants under a programme that is not billed" => r with { Grants = [.. r.Grants.Select(g => g with { ProgrammeId = "other" })], SubsidyCredits = [] },
        "grants on other learners" => r with { Grants = [.. r.Grants.Select(g => g with { LearnerId = "x" + g.LearnerId, CertificateNumber = "x" + g.Id })], SubsidyCredits = [] },
        "everyone has one name and birth date" => r with
        {
            Learners = [.. r.Learners.Select(l => l with { LastName = "Kunwari", FirstName = "Subok", MiddleName = null, BirthDate = new DateOnly(2015, 5, 5) })],
        },
        "everyone has one LRN" => r with { BillingLines = [.. r.BillingLines.Select(l => l with { Lrn = "999912345678" })] },
        "everyone billed twice" => r with { BillingLines = [.. r.BillingLines, .. r.BillingLines.Select(l => l with { Id = l.Id + "-again" })] },
        "one bill for each learner" => r with { BillingLines = [.. r.BillingLines.Select(l => l with { BillingId = l.Id })], BillingSummary = [.. r.BillingLines.Where(l => l.Status != BillingLineStatus.Cancelled).Select(l => new BillingSummaryLine(l.Id, l.ProgrammeId, l.GradeLevel, 1, l.Amount))] },
        "nobody billed in one programme but credited" => r with { BillingLines = [.. r.BillingLines.Where(l => l.ProgrammeId != TestSchool.Elementary)], BillingSummary = [] },
        _ => r,
    };
}
