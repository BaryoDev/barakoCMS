using PhSchool.Rules;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Demo;

/// <summary>What can go wrong after the bill went out. These cases move the check to a later day, and the page says so.</summary>
internal static partial class PlantedMistakes
{
    private const string FromTheProgram = "Money from the program";
    private const string Children = "Two children, and papers";
    private const string Twin = "learner-5";
    private const string Later = "In this trial the bill went out on 10 September 2027, and today is 15 October 2027.";
    private static readonly DateOnly BilledOn = new(2027, 9, 10);
    private static readonly DateOnly PaidOn = new(2027, 10, 8);

    private static PlantedMistake[] Money() =>
    [
        new(
            "paid-in-parts",
            "Half came in",
            $"{Later} Half of the money came in for each learner. That is no mistake.",
            r => Sent(r) with { BillingLines = Edit(Sent(r).BillingLines, _ => true, l => l with { ReceivedAmount = Half(l.Amount), ReceivedOn = PaidOn }) },
            FromTheProgram),
        new(
            "not-marked-paid",
            "Money came in, line not marked",
            $"{Later} The money came in. The line of {Learner} is not marked paid.",
            r => Paid(r) with
            {
                BillingLines = Edit(Paid(r).BillingLines, l => l.LearnerId == Learner, l => l with { Status = BillingLineStatus.Sent, ReceivedAmount = null, ReceivedOn = null }),
                Receivables = Sent(r).Receivables,
            },
            FromTheProgram),
        new(
            "paid-short",
            "Too little came in",
            $"{Later} For {Learner}, 1,000.00 less came in than was billed, and the line is marked paid.",
            r => Received(r, Learner, a => a - Centavos.FromPesos(1000m)),
            FromTheProgram),
        new(
            "paid-too-much",
            "Too much came in",
            $"{Later} For {Learner}, 1,000.00 more came in than was billed.",
            r => Received(r, Learner, a => a + Centavos.FromPesos(1000m)),
            FromTheProgram),
        new(
            "account-differs",
            "Bill and account do not agree",
            $"{Later} The bill says all the money came in for {Learner}. The account shows 800.00 less.",
            r => Paid(r) with { SubsidyPayments = Edit(Paid(r).SubsidyPayments!, p => p.LearnerId == Learner, p => p with { Amount = p.Amount - Centavos.FromPesos(800m) }) },
            FromTheProgram),
        new(
            "money-without-claim",
            "Money for a learner not on the bill",
            $"{Later} Money from the program is on the account of {NoVoucher}, who has no voucher.",
            r => Paid(r) with { SubsidyPayments = [.. Paid(r).SubsidyPayments!, Paid(r).SubsidyPayments![0] with { Id = "received-2", LearnerId = NoVoucher }] },
            FromTheProgram),
    ];

    private static PlantedMistake[] ChildrenAndPapers() =>
    [
        new(
            "same-child",
            "Two learners who look alike",
            $"{Twin} is now on record as Bakya, Andoi T., born on the same day as {OtherLearner}.",
            Alike,
            Children),
        new(
            "two-children",
            "Two different children, checked",
            "The registrar compared the birth certificates of Bakya, Andoy T. and Bakya, Andoi T. They are two different children, and that is on record. The check does not ask again.",
            r => Alike(r) with { CheckedPairs = [new TwoChildren(OtherLearner, Twin, new DateOnly(2027, 7, 14))] },
            Children),
        new(
            "paper-waived",
            "A paper the school waived",
            $"The school waived the proof of income class of {Learner}. It is not on file.",
            r => WithoutProof(r, Learner) with { Documents = [.. WithoutProof(r, Learner).Documents!, new DocumentOnFile(Learner, Proof, null, IsWaived: true)] },
            Children),
        new(
            "paper-after-bill",
            "A paper that came too late",
            $"{Later} The bill says all papers were complete on 6 September 2027. The proof of income class of {Learner} came on 20 September 2027.",
            r => Sent(r) with { Documents = Edit(r.Documents!, d => d.LearnerId == Learner && d.Kind == Proof, d => d with { ReceivedOn = new DateOnly(2027, 9, 20) }) },
            Children),
    ];

    private static VoucherRecords Sent(VoucherRecords r) => r with
    {
        AsOf = new DateOnly(2027, 10, 15),
        BillingLines = Edit(r.BillingLines, _ => true, l => l with { Status = BillingLineStatus.Sent }),
        Receivables = [new BillingReceivable("bill-1", VoucherDesk.Programme, new DateOnly(2027, 9, 6), null, BilledOn)],
    };

    private static VoucherRecords Paid(VoucherRecords r) => Sent(r) with
    {
        Receivables = [.. Sent(r).Receivables!.Select(b => b with { PaidOn = PaidOn })],
        BillingLines = Edit(r.BillingLines, _ => true, l => l with { Status = BillingLineStatus.Paid, ReceivedAmount = l.Amount, ReceivedOn = PaidOn }),
        SubsidyPayments = [.. r.BillingLines.Select(l => new SubsidyPayment($"received-{l.LearnerId["learner-".Length..]}", l.LearnerId, l.ProgrammeId, l.SchoolYear, l.Amount, PaidOn))],
    };

    private static VoucherRecords Received(VoucherRecords r, string learnerId, Func<Centavos, Centavos> amount) => Paid(r) with
    {
        BillingLines = Edit(Paid(r).BillingLines, l => l.LearnerId == learnerId, l => l with { ReceivedAmount = amount(l.Amount) }),
        SubsidyPayments = Edit(Paid(r).SubsidyPayments!, p => p.LearnerId == learnerId, p => p with { Amount = amount(p.Amount) }),
    };

    private static VoucherRecords Alike(VoucherRecords r)
    {
        Learner one = r.Learners.First(l => l.Id == OtherLearner);
        return r with { Learners = Edit(r.Learners, l => l.Id == Twin, l => one with { Id = l.Id, Lrn = l.Lrn, FirstName = "Andoi" }) };
    }

    private static Centavos Half(Centavos amount) => new(amount.Value / 2);
}
