using System.Text.RegularExpressions;
using FluentAssertions;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using Xunit;

namespace PhSchool.Rules.Tests.Vouchers;

/// <summary>Does for every planted mistake what its finding says, and checks again until nothing is left to do.</summary>
public partial class EveryRemedyTests
{
    private const int MostRounds = 6;

    /// <summary>Nothing on record is wrong in itself, so putting a named record right does not settle these.</summary>
    private static readonly string[] SettledOutsideTheRecords = ["more grantees than slots", "left off the bill of the second instalment"];

    /// <summary>What was made and paid a second time. The lines and the bill that came first are right.</summary>
    private static readonly PlantedMistake[] PaidASecondTime =
    [
        new("a whole paid bill made twice", VoucherCodes.BillRepeats, FindingSeverity.Error, (s, _) => PayAgain(s, l => l.BillingId == TwoCutOffSchool.FirstBill, "bill-made-again")),
        new("one paid line entered twice", VoucherCodes.SameLearnerTwice, FindingSeverity.Error, (s, random) =>
        {
            List<string> ids = s.PlainBilled(TestSchool.Senior);
            string id = ids[random.Next(ids.Count)];
            PayAgain(s, l => l.LearnerId == id && l.Status == BillingLineStatus.Paid, TwoCutOffSchool.FirstBill);
            return id;
        }),
    ];

    public static TheoryData<string> Correctable => [.. PlantedMistakes.All.Select(m => m.Name).Except(SettledOutsideTheRecords)];

    public static TheoryData<string> TakenOff => [.. PlantedMistakes.All.Where(m => SaysToTakeOff().IsMatch(Planted(m.Name, 3).School.Problems()[0].Action)).Concat(PaidASecondTime).Select(m => m.Name)];

    [GeneratedRegex("take (it|them|the lines?|the other line|line \\S+) off|take the line off|[Cc]ancel (the extra|the other|the line)|goes back: PHP")]
    private static partial Regex SaysToTakeOff();

    [GeneratedRegex("(?<keep>[Kk]eep (?:bill|bills|line|lines) (?:[^.]*?))?(?<id>(?:line|bill)-[A-Za-z0-9-]+)")]
    private static partial Regex Named();

    [Theory]
    [MemberData(nameof(Correctable))]
    public void The_records_a_finding_names_are_the_ones_to_correct(string name)
    {
        for (int seed = 0; seed < 4; seed++)
        {
            (TestSchool school, TestSchool clean, _) = Planted(name, seed);

            school.PutRight(clean, school.Problems().Single());

            school.Problems().Should().BeEmpty("seed {0}: {1}", seed, PlantedMistakeTests.Messages(school.Problems()));
        }
    }

    [Theory]
    [MemberData(nameof(TakenOff))]
    public void Taking_a_line_off_ends_without_an_error_and_never_blames_a_right_line(string name)
    {
        for (int seed = 0; seed < 4; seed++)
        {
            (TestSchool school, TestSchool clean, string id) = Planted(name, seed);
            HashSet<string> right = RightLinesAndBills(school, clean, id);
            List<string> told = [];
            school.Summarise();
            for (int round = 0; round < MostRounds && school.Problems() is { Count: > 0 } problems; round++)
            {
                told.Add(PlantedMistakeTests.Messages(problems));
                problems.SelectMany(p => Blamed(p.Action)).Should().NotContain(b => right.Contains(b), "seed {0}: {1}", seed, string.Join(" THEN ", told));
                problems.ForEach(p => Follow(school, clean, p, right));
            }

            school.Problems().Should().BeEmpty("seed {0}: {1}", seed, string.Join(" THEN ", told));
        }
    }

    [Fact]
    public void Both_ways_are_walked_for_many_mistakes()
    {
        Correctable.Should().HaveCountGreaterThan(80);
        TakenOff.Should().HaveCountGreaterThan(20);
        PlantedMistakes.All.Select(m => m.Name).Should().Contain(SettledOutsideTheRecords);
    }

    private static (TestSchool School, TestSchool Clean, string Id) Planted(string name, int seed)
    {
        TestSchool school = TestSchool.Clean();
        string id = PlantedMistakes.All.Concat(PaidASecondTime).Single(m => m.Name == name).Plant(school, new Random(seed));
        TestSchool clean = TestSchool.Clean();
        return (school, clean, id);
    }

    private static string PayAgain(TestSchool school, Func<VoucherBillingLine, bool> which, string bill)
    {
        List<VoucherBillingLine> again = [.. school.Lines.Where(l => which(l) && l.Status == BillingLineStatus.Paid).Select(l => l with { Id = l.Id + "-again", BillingId = bill, ReceivedOn = TestSchool.PaidOn.AddDays(3) })];
        school.Lines.AddRange(again);
        school.Payments.AddRange(again.Select(l => new SubsidyPayment("payment-" + l.Id, l.LearnerId, l.ProgrammeId, TestSchool.Year, l.Amount, l.ReceivedOn!.Value)));
        if (school.Bills.TrueForAll(b => b.BillingId != bill))
        {
            school.Bills.Add(new BillingReceivable(bill, TestSchool.Senior, TestSchool.PapersCompleteOn, TestSchool.PaidOn.AddDays(3), TestSchool.BilledOn));
        }

        return bill;
    }

    private static IEnumerable<string> Blamed(string action) =>
        Named().Matches(action).Where(m => !m.Groups["keep"].Success).Select(m => m.Groups["id"].Value.TrimEnd('-', '.'));

    /// <summary>
    /// Every line and bill the mistake did not touch. The lines of the learner it is about are right only when the
    /// mistake is a line too many.
    /// </summary>
    private static HashSet<string> RightLinesAndBills(TestSchool school, TestSchool clean, string id)
    {
        HashSet<VoucherBillingLine> asBefore = [.. clean.Lines.Intersect(school.Lines)];
        bool isOneTooMany = school.Lines.Count(l => l.LearnerId == id) > clean.Lines.Count(l => l.LearnerId == id);
        HashSet<string> touched = [.. school.Lines.Except(clean.Lines).Concat(clean.Lines.Except(school.Lines)).Select(l => l.BillingId), id];
        return
        [
            .. asBefore.Where(l => l.LearnerId != id || isOneTooMany).Select(l => l.Id),
            .. clean.Bills.Select(b => b.BillingId).Except(touched),
        ];
    }

    private static void Follow(TestSchool school, TestSchool clean, VoucherFinding finding, HashSet<string> right)
    {
        HashSet<string> ids = [.. finding.Records.Select(r => r.Id)];
        List<string> learners = [.. finding.Records.Where(r => r.Kind == RecordKind.Learner).Select(r => r.Id)];
        switch (finding.Code)
        {
            case VoucherCodes.PaidLineCancelled when finding.Severity == FindingSeverity.Error:
                TakeOff(school, l => l.LearnerId == learners.Single());
                break;
            case VoucherCodes.PaidTooMuch when school.Payments.Where(p => p.LearnerId == learners.Single()).Sum(p => p.Amount.Value) < school.Lines.Where(l => ids.Contains(l.Id)).Sum(l => l.ReceivedAmount?.Value ?? 0):
                school.EditLines(learners.Single(), l => l with { ReceivedAmount = l.ReceivedAmount is null ? null : l.Amount });
                break;
            case VoucherCodes.LrnOnAnotherRecord:
                school.Learners.RemoveAll(l => learners.Contains(l.Id) && clean.Learners.TrueForAll(c => c.Id != l.Id));
                break;
            case VoucherCodes.PaidLineCancelled when learners.Distinct().Count() > 1:
                foreach (VoucherBillingLine line in school.Lines.Where(l => ids.Contains(l.Id) && l.Status == BillingLineStatus.Cancelled).ToList())
                {
                    SendBack(school, line.LearnerId, $"goes back: PHP {line.Amount}");
                }

                break;
            case VoucherCodes.PaidLineCancelled or VoucherCodes.MoneyWithoutClaim or VoucherCodes.PaidTooMuch:
                SendBack(school, learners.Single(), finding.Action);
                break;
            case VoucherCodes.NotBilled or VoucherCodes.TwoGrants:
                EndGrants(school, g => ids.Contains(g.Id));
                break;
            case VoucherCodes.CreditWithoutGrant or VoucherCodes.CreditDiffers or VoucherCodes.NeverCredited:
                school.Credits.AddRange([.. school.Credits.Where(c => ids.Contains(c.Id)).Select(c => c with { Id = c.Id + "-void", Amount = -c.Amount })]);
                break;
            case VoucherCodes.ProbableDuplicate or VoucherCodes.MaybeSameChild or VoucherCodes.SameLrn when learners.Exists(l => clean.Learners.TrueForAll(c => c.Id != l)):
                string other = learners.Single(l => clean.Learners.TrueForAll(c => c.Id != l));
                TakeOff(school, l => l.LearnerId == other);
                if (school.Grants.Exists(g => g.LearnerId == other))
                {
                    EndGrants(school, g => g.LearnerId == other);
                    school.ReverseCredit(other);
                }

                break;
            case VoucherCodes.BillRepeats:
                TakeOff(school, l => ids.Contains(l.BillingId) && !right.Contains(l.BillingId));
                break;
            default:
                TakeOff(school, l => ids.Contains(l.Id) && !right.Contains(l.Id));
                break;
        }
    }

    private static void TakeOff(TestSchool school, Func<VoucherBillingLine, bool> which)
    {
        TestSchool.Edit(school.Lines, l => l.Status != BillingLineStatus.Cancelled && which(l), l => l with { Status = BillingLineStatus.Cancelled });
        school.Summarise();
    }

    private static void EndGrants(TestSchool school, Func<VoucherGrant, bool> which) =>
        TestSchool.Edit(school.Grants, g => g.Status != GrantStatus.Ended && which(g), g => g with { Status = GrantStatus.Ended, EndedOn = TestSchool.FirstDay });

    /// <summary>Posts exactly the amount the finding says goes back.</summary>
    private static void SendBack(TestSchool school, string learner, string action)
    {
        Match amount = Regex.Match(action, @"goes back: PHP ([0-9,]+\.[0-9]{2})");
        amount.Success.Should().BeTrue(action);
        Centavos back = Centavos.FromPesos(decimal.Parse(amount.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        string programme = school.Payments.Find(p => p.LearnerId == learner)?.ProgrammeId
            ?? school.Lines.First(l => l.LearnerId == learner && l.Status == BillingLineStatus.Cancelled && l.ReceivedAmount is not null).ProgrammeId;
        school.Payments.Add(new SubsidyPayment("back-" + learner, learner, programme, TestSchool.Year, -back, new DateOnly(2027, 11, 4)));
    }
}
