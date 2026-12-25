using PhSchool.Rules;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Demo;

/// <summary>One mistake to put in the copy of the records that the check reads. The school's own records stay as they are.</summary>
internal sealed record PlantedMistake(string Code, string Label, string What, Func<VoucherRecords, VoucherRecords> Plant, string Group = "");

internal static partial class PlantedMistakes
{
    private const string Learner = "learner-3";
    private const string OtherLearner = "learner-1";
    private const string NoVoucher = "learner-2";
    private const string Early = "learner-6";
    private const string Short = "learner-8";
    private const string Proof = "proof-of-income-class";
    private const string Rare = "Harder to see";
    private static readonly DateOnly LeftOn = new(2027, 6, 25);

    public static IReadOnlyList<PlantedMistake> All { get; } =
    [
        new(
            "several",
            "Several at once",
            $"Four mistakes, for four learners. {Learner} is billed twice. {Early} left on 25 June 2027. {Short} is billed 500.00 less than the grant. The proof of income class of {OtherLearner} is not on file.",
            r => WithoutProof(Less(LeftEarly(Twice(r), Early), Short), OtherLearner)),
        new(
            "left-early",
            "Billed, but left early",
            $"{Learner} now left on 25 June 2027 and is still on the bill.",
            r => LeftEarly(r, Learner)),
        new(
            "billed-twice",
            "Billed twice",
            $"{Learner} is now on the bill two times.",
            Twice),
        new(
            "amount-differs",
            "Billed the wrong amount",
            $"{Learner} is now billed 500.00 less than the grant.",
            r => Less(r, Learner)),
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
            r => WithoutProof(r, Learner)),
        .. Money(),
        .. ChildrenAndPapers(),
        .. RareOnes(),
        .. Notes(),
    ];

    /// <summary>These are harder to see in the records. Two of them need a programme rule nobody here has read, so one is made up.</summary>
    private static PlantedMistake[] RareOnes() =>
    [
        new(
            "enrolled-twice",
            "Enrolled twice at once",
            $"{Learner} now has two enrolments at the same time.",
            r => r with { Enrolments = [.. r.Enrolments, r.Enrolments.First(e => e.LearnerId == Learner) with { Id = "enrolment-3-again" }] },
            Rare),
        new(
            "impossible-attendance",
            "Attendance that cannot be",
            $"{Learner} now has 3 more days present in June than there were school days.",
            r => r with
            {
                Attendance = Edit(r.Attendance!, a => a.LearnerId == Learner && a.Month.Month == 6, a => a with { DaysPresent = a.SchoolDays + 3 }),
            },
            Rare),
        new(
            "lrn-on-another",
            "One LRN, two learners",
            $"{NoVoucher}, who has no voucher, now has the same LRN as {Learner}.",
            r => r with { Learners = Edit(r.Learners, l => l.Id == NoVoucher, l => l with { Lrn = Line(r, Learner).Lrn }) },
            Rare),
        new(
            "certificate-on-another",
            "Certificate on another grant",
            $"{NoVoucher}, who is not on the bill, now has a grant with the certificate number of {Learner}.",
            r => r with
            {
                Grants = [.. r.Grants, r.Grants.First(g => g.LearnerId == Learner) with { Id = "grant-2", LearnerId = NoVoucher }],
            },
            Rare),
        new(
            "wrong-year",
            "Wrong school year",
            $"The bill for {Learner} now says school year 2028-2029.",
            r => r with { BillingLines = Edit(r.BillingLines, l => l.LearnerId == Learner, l => l with { SchoolYear = new SchoolYear(2028) }) },
            Rare),
        new(
            "wrong-instalment",
            "An instalment that does not exist",
            $"{Learner} is now billed for instalment 3. The program is made to pay in 2, only for this trial.",
            r => r with
            {
                Programmes = Edit(r.Programmes, p => p.Id == VoucherDesk.Programme, p => p with { InstalmentsPerYear = PolicyValue<int>.Assumed(2, "Made up for this page.") }),
                BillingLines = Edit(r.BillingLines, l => l.LearnerId == Learner, l => l with { Instalment = 3 }),
            },
            Rare),
        new(
            "impossible-amount",
            "An amount that cannot be",
            $"{Learner} is now billed for less than zero.",
            r => r with { BillingLines = Edit(r.BillingLines, l => l.LearnerId == Learner, l => l with { Amount = -l.Amount }) },
            Rare),
        new(
            "impossible-charges",
            "Fees below zero",
            $"The tuition charged to {Learner} is now below zero.",
            r => r with { Charges = Edit(r.Charges!, c => c.LearnerId == Learner, c => c with { Tuition = -c.Tuition }) },
            Rare),
        new(
            "same-grade-last-year",
            "Same grade last year",
            $"{Learner} was now also in Grade 7 for part of last school year. The program is made to refuse repeaters, only for this trial.",
            r => r with
            {
                Programmes = Edit(r.Programmes, p => p.Id == VoucherDesk.Programme, p => p with { RepeaterMayContinue = PolicyValue<bool>.Assumed(false, "Made up for this page.") }),
                Enrolments =
                [
                    .. r.Enrolments,
                    r.Enrolments.First(e => e.LearnerId == Learner) with
                    {
                        Id = "enrolment-3-last-year", SchoolYear = new SchoolYear(2026), Status = EnrolmentStatus.Dropped, EnrolledOn = new DateOnly(2026, 6, 8), LeftOn = new DateOnly(2026, 9, 4),
                    },
                ],
            },
            Rare),
    ];

    /// <summary>Nothing is wrong yet. The check only says what to look at before the bill goes out.</summary>
    private static PlantedMistake[] Notes() =>
    [
        new(
            "credit-not-posted",
            "Voucher not on the account yet",
            $"The voucher of {Learner} is on the draft bill and now not on the account.",
            r => r with { SubsidyCredits = [.. r.SubsidyCredits!.Where(c => c.LearnerId != Learner)] },
            Rare),
        new("no-summary", "No summary by grade", "The draft bill now has no summary by grade.", r => r with { BillingSummary = [] }, Rare),
        new(
            "grant-ended",
            "Grant ended, cut-off not known",
            $"The grant of {Learner} now ended on 25 June 2027. The billing cut-off is now not known, only for this trial.",
            r => r with
            {
                Programmes = Edit(r.Programmes, p => p.Id == VoucherDesk.Programme, p => p with { CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Unknown("Taken out for this trial.") }),
                Grants = Edit(r.Grants, g => g.LearnerId == Learner, g => g with { Status = GrantStatus.Ended, EndedOn = LeftOn }),
            },
            Rare),
    ];

    private static VoucherRecords Twice(VoucherRecords r) => r with { BillingLines = [.. r.BillingLines, Line(r, Learner) with { Id = "line-3-again" }] };

    private static VoucherRecords Less(VoucherRecords r, string learnerId) =>
        r with { BillingLines = Edit(r.BillingLines, l => l.LearnerId == learnerId, l => l with { Amount = l.Amount - Centavos.FromPesos(500m) }) };

    private static VoucherRecords WithoutProof(VoucherRecords r, string learnerId) =>
        r with { Documents = [.. r.Documents!.Where(d => d.LearnerId != learnerId || d.Kind != Proof)] };

    private static VoucherRecords LeftEarly(VoucherRecords r, string learnerId) => r with
    {
        Enrolments = Edit(r.Enrolments, e => e.LearnerId == learnerId, e => e with { Status = EnrolmentStatus.Dropped, LeftOn = LeftOn }),
        Attendance = [.. r.Attendance!.Where(a => a.LearnerId != learnerId || a.Month < LeftOn)],
    };

    private static VoucherBillingLine Line(VoucherRecords records, string learnerId) => records.BillingLines.First(l => l.LearnerId == learnerId);

    private static List<T> Edit<T>(IReadOnlyList<T> list, Func<T, bool> which, Func<T, T> change) => [.. list.Select(x => which(x) ? change(x) : x)];
}
