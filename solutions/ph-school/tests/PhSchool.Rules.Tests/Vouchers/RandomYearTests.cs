using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>A correct school year stays free of Errors and Warnings on whichever day somebody presses the button.</summary>
public class RandomYearTests(ITestOutputHelper output)
{
    private const int Years = 40;

    public static TheoryData<string> Days =>
        ["2027-08-20", "2027-08-31", "2027-09-01", "2027-09-30", "2027-10-31", "2027-11-05", "2027-12-10", "2028-01-31", "2028-02-01", "2028-02-20", "2028-03-15", "2028-07-10"];

    [Theory]
    [MemberData(nameof(Days))]
    public void A_correct_year_gives_no_error_and_no_warning_on_this_day(string day)
    {
        List<string> alarms = [];
        for (int seed = 0; seed < Years; seed++)
        {
            (VoucherRecords records, Dictionary<string, string> kindOf) = RandomYear.Read(seed, DateOnly.Parse(day));
            records.Enrolments.Should().NotBeEmpty();
            alarms.AddRange(VoucherCheck.Run(records)
                .Where(f => f.Severity != FindingSeverity.Info)
                .Select(f => $"seed {seed}: {f.Code} [{string.Join(", ", f.Records.Select(r => kindOf.GetValueOrDefault(r.Id)).Where(k => k is not null).Distinct())}] {f.Message}"));
        }

        output.WriteLine($"{day}: {Years} years, {alarms.Count} false alarms");
        alarms.GroupBy(a => a[(a.IndexOf(':') + 1)..(a.IndexOf(']') + 1)]).Select(g => $"{g.Count()} x {g.First()}").Should().BeEmpty("there were {0} in all", alarms.Count);
    }

    [Fact]
    public void The_year_holds_the_kinds_a_reviewer_found_wrongly_reported()
    {
        (VoucherRecords records, Dictionary<string, string> kindOf) = RandomYear.Read(1, new DateOnly(2028, 7, 10));
        void Each(string kind, Func<List<VoucherBillingLine>, bool> holds)
        {
            string[] learners = [.. kindOf.Where(k => k.Value == kind).Select(k => k.Key)];
            learners.Should().HaveCountGreaterThanOrEqualTo(3);
            learners.Count(id => holds([.. records.BillingLines.Where(l => l.LearnerId == id && l.Status == BillingLineStatus.Paid)])).Should().Be(learners.Length, kind);
        }

        Each("rest on a new bill", lines => lines.Select(l => l.BillingId).Distinct().Count() == 2);
        Each("raised", lines => lines.Exists(l => l.Id.EndsWith("-raised")));
        Each("newcomer", lines => lines.Count == 1 && lines[0].Instalment == 2);
        Each("left between", lines => lines.Count == 1 && lines[0].Instalment == 1);
        Each("left early", lines => lines.Count == 0);
        records.SubsidyPayments!.Count(p => p.Amount.IsNegative).Should().Be(3);
        records.Learners.Should().Contain(l => l.Id.EndsWith("-twin"));
    }

    [Theory]
    [InlineData("2027-12-10")]
    [InlineData("2028-01-31")]
    [InlineData("2028-07-10")]
    public void The_first_half_billed_twice_is_an_error_on_every_day(string day)
    {
        for (int seed = 0; seed < Years; seed++)
        {
            (VoucherRecords records, _) = RandomYear.Read(seed, DateOnly.Parse(day));
            List<VoucherBillingLine> again = [.. records.BillingLines
                .Where(l => l.BillingId == TwoCutOffSchool.FirstBill && l.Status != BillingLineStatus.Cancelled)
                .Select(l => l with { Id = l.Id + "-again", BillingId = "bill-again", Status = BillingLineStatus.Sent, ReceivedAmount = null, ReceivedOn = null })];
            again.Should().NotBeEmpty();
            VoucherRecords twice = records with
            {
                BillingLines = [.. records.BillingLines, .. again],
                Receivables = [.. records.Receivables!, new BillingReceivable("bill-again", TestSchool.Senior, new DateOnly(2027, 10, 25), null, new DateOnly(2027, 10, 20))],
            };

            VoucherCheck.Run(twice).Should().Contain(f => f.Severity == FindingSeverity.Error && f.Records.Any(r => r.Id == "bill-again"), "seed {0}", seed);
        }
    }
}
