using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>
/// The starting table for SY 2027-2028. Values from RA 12327 name their section. Everything else is an
/// assumption, and a value we have no ground for is left unknown, so the check reports that it could not run.
/// </summary>
public static class VoucherProgrammeTable
{
    public const string Esc = "esc";
    public const string SeniorHighVoucher = "shs-voucher";
    public const string ElementaryVoucher = "elementary-voucher";

    private const string General = "From general knowledge of the programme, not from its guidelines.";
    private const string RulesNotOut = "The rules that carry out RA 12327 have not been read.";
    private const string HoldersContinue =
        "Section 18 of RA 12327 lets current holders continue until they finish basic education. "
        + "Whether this case ends a grant has not been read.";

    public static IReadOnlyList<VoucherProgramme> For2027() =>
    [
        Common(Esc, "Education Service Contracting (junior high)", 7, 10, [SeniorHighVoucher, ElementaryVoucher]) with
        {
            RepeaterMayContinue = PolicyValue<bool>.Unknown(HoldersContinue),
            TransfereeMayContinue = PolicyValue<bool>.Unknown(HoldersContinue),
            UsesSlots = PolicyValue<bool>.Assumed(true, General),
        },
        Common(SeniorHighVoucher, "Senior high school voucher", 11, 12, [Esc, ElementaryVoucher]) with
        {
            RepeaterMayContinue = PolicyValue<bool>.Unknown(HoldersContinue),
            TransfereeMayContinue = PolicyValue<bool>.Unknown(HoldersContinue),
            UsesSlots = PolicyValue<bool>.Assumed(false, General),
        },
        Common(ElementaryVoucher, "Kindergarten and elementary voucher", 0, 6, [Esc, SeniorHighVoucher]) with
        {
            FirstSchoolYear = PolicyValue<SchoolYear>.Known(new SchoolYear(2027), Ra12327.StartAndContinuing),
            FundingCondition = "Section 18 of RA 12327 starts this programme in SY 2027-2028 only if there are funds.",
            RepeaterMayContinue = PolicyValue<bool>.Unknown(RulesNotOut),
            TransfereeMayContinue = PolicyValue<bool>.Unknown(RulesNotOut),
            UsesSlots = PolicyValue<bool>.Unknown(RulesNotOut),
        },
    ];

    private static VoucherProgramme Common(string id, string name, int firstGrade, int lastGrade, string[] excludes) =>
        new(id, name, new SchoolYear(2027))
        {
            Grades = PolicyValue<IReadOnlyList<GradeLevel>>.Assumed(
                [.. Enumerable.Range(firstGrade, lastGrade - firstGrade + 1).Select(g => new GradeLevel(g))], General),
            MayNotCombineWith = PolicyValue<IReadOnlyList<string>>.Assumed(excludes, General),
            LrnRequired = PolicyValue<bool>.Assumed(true, General),
            DaysToPay = PolicyValue<int>.Known(60, Ra12327.PaymentPeriod),
            RequiredDocuments = PolicyValue<IReadOnlyList<RequiredDocument>>.Assumed(
                [
                    new RequiredDocument("proof-of-citizenship", EveryYear: false, Ra12327.WhoMayReceive),
                    new RequiredDocument("proof-of-income-class", EveryYear: false, Ra12327.WhoMayReceive),
                    new RequiredDocument("previous-report-card", EveryYear: true, LowestGrade: new GradeLevel(1)),
                    new RequiredDocument("signed-grant-form", EveryYear: true),
                ],
                General),
        };
}
