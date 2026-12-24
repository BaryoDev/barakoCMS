using PhSchool.Rules;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Demo;

/// <summary>One mistake to put in the copy of the records that the check reads. The school's own records stay as they are.</summary>
internal sealed record PlantedMistake(string Code, string Label, string What, Func<VoucherRecords, VoucherRecords> Plant);

internal static class PlantedMistakes
{
    private const string Learner = "learner-3";
    private const string OtherLearner = "learner-1";
    private static readonly DateOnly LeftOn = new(2027, 6, 25);

    public static IReadOnlyList<PlantedMistake> All { get; } =
    [
        new(
            "left-early",
            "Billed, but left early",
            $"{Learner} now left on 25 June 2027 and is still on the bill.",
            r => r with
            {
                Enrolments = Edit(r.Enrolments, e => e.LearnerId == Learner, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = LeftOn }),
                Attendance = [.. r.Attendance!.Where(a => a.LearnerId != Learner || a.Month < LeftOn)],
            }),
        new(
            "billed-twice",
            "Billed twice",
            $"{Learner} is now on the bill two times.",
            r => r with { BillingLines = [.. r.BillingLines, Line(r, Learner) with { Id = "line-3-again" }] }),
        new(
            "amount-differs",
            "Billed the wrong amount",
            $"{Learner} is now billed 500.00 more than the grant.",
            r => r with { BillingLines = Edit(r.BillingLines, l => l.LearnerId == Learner, l => l with { Amount = l.Amount + Centavos.FromPesos(500m) }) }),
        new(
            "not-enrolled",
            "Billed, but never enrolled",
            $"{Learner} now only applied, and is still on the bill.",
            r => r with
            {
                Enrolments = Edit(r.Enrolments, e => e.LearnerId == Learner, e => e with { Status = EnrolmentStatus.Applied, EnrolledOn = null }),
            }),
        new(
            "same-certificate",
            "One certificate, two learners",
            $"{Learner} is now billed with the certificate number of {OtherLearner}.",
            r => r with
            {
                BillingLines = Edit(r.BillingLines, l => l.LearnerId == Learner, l => l with { CertificateNumber = Line(r, OtherLearner).CertificateNumber }),
            }),
        new(
            "paper-missing",
            "A paper is missing",
            $"The proof of income class of {Learner} is now not on file.",
            r => r with { Documents = [.. r.Documents!.Where(d => d.LearnerId != Learner || d.Kind != "proof-of-income-class")] }),
    ];

    private static VoucherBillingLine Line(VoucherRecords records, string learnerId) => records.BillingLines.First(l => l.LearnerId == learnerId);

    private static List<T> Edit<T>(IReadOnlyList<T> list, Func<T, bool> which, Func<T, T> change) => [.. list.Select(x => which(x) ? change(x) : x)];
}
