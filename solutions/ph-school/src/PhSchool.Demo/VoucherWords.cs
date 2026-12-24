using PhSchool.Rules.Vouchers;

namespace PhSchool.Demo;

/// <summary>The finding codes a school office would not guess from the text of the finding, in plain words.</summary>
internal static class VoucherWords
{
    public static string? Heading(string code) => code switch
    {
        VoucherCodes.TwoEnrolments => "Enrolled twice at the same time",
        VoucherCodes.AttendanceNotPossible => "The attendance numbers cannot be true",
        VoucherCodes.LrnOnAnotherRecord => "Two learners have the same LRN",
        VoucherCodes.CertificateOnAnotherGrant => "Two grants have the same certificate number",
        VoucherCodes.SchoolYearDiffers => "The bill has a line for the wrong school year",
        VoucherCodes.InstalmentWrong => "Billed for an instalment that does not exist, or too early",
        VoucherCodes.AmountNotPossible => "The billed amount cannot be right",
        VoucherCodes.ChargesNotPossible => "The learner's fees add up to less than zero",
        VoucherCodes.LeftSameGradeLastYear => "In the same grade for part of last year",
        VoucherCodes.CreditVoided => "The voucher was taken back, but it is still on the bill",
        VoucherCodes.CreditNotPosted => "On the draft bill, but not on the account yet",
        VoucherCodes.NoSummary => "The bill has no summary by grade",
        VoucherCodes.GrantEnded => "The grant has ended",
        _ => null,
    };
}
