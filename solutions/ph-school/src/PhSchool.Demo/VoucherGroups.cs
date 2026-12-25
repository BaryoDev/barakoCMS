namespace PhSchool.Demo;

/// <summary>What a finding is about, with the titles and the order that the staff screen of the real system uses.</summary>
internal static class VoucherGroups
{
    private static readonly (string Title, string[] Codes)[] All =
    [
        ("Who is on the bill", "UNKNOWN-LEARNER NO-ENROLMENT NEVER-ATTENDED NO-ATTENDANCE-RECORD ATTENDANCE-STARTS-LATE ATTENDANCE-STOPS PRESENT-AFTER-LEAVING ATTENDANCE-NOT-POSSIBLE ENROLLED-AFTER-CUT-OFF LEFT-BEFORE-CUT-OFF LEFT-DATE-MISSING ENROLMENT-CANCELLED TWO-ENROLMENTS INFO-ENROLMENT-DATE-MISSING".Split(' ')),
        ("Billed twice, or mixed up with another child", "BILL-REPEATS MAYBE-ONE-BILL-TWICE BILLED-TWICE SAME-LRN SAME-CERTIFICATE PROBABLE-DUPLICATE MAYBE-SAME-CHILD BILLED-BY-TWO-SCHOOLS LRN-SWAPPED LRN-ON-ANOTHER-RECORD CERTIFICATE-ON-ANOTHER-GRANT INFO-OTHER-SCHOOLS".Split(' ')),
        ("Money received from the program", "MONEY-WITHOUT-CLAIM PAID-BILL-WITHOUT-LINES PAID-TOO-MUCH SENT-BACK-TOO-MUCH PAYMENT-DIVIDED PAID-LINE-CANCELLED PAID-SHORT PAYMENT-DIFFERS PAYMENT-INCOMPLETE PAID-BEFORE-BILLED NOT-MARKED-PAID INFO-PART-PAID INFO-PAYMENT-NOT-POSTED INFO-AWAITING-PAYMENT INFO-PAID-LATE".Split(' ')),
        ("Whether the voucher covers this learner", "BEFORE-PROGRAMME-BEGAN NO-GRANT GRANT-ENDED TWO-GRANTS GRADE-DIFFERS GRADE-DOES-NOT-FOLLOW GRADE-NOT-COVERED TWO-PROGRAMMES REPEATER TRANSFEREE INFO-GRANT-AFTER-BILL INFO-LEFT-SAME-GRADE-LAST-YEAR INFO-FUNDS-TO-CONFIRM".Split(' ')),
        ("Amounts billed, and what is on the account", "SCHOOL-YEAR-DIFFERS INSTALMENT-WRONG AMOUNT-NOT-POSSIBLE AMOUNT-DIFFERS AMOUNT-NOT-PUBLISHED ABOVE-CHARGES CHARGES-NOT-POSSIBLE NO-CHARGES CHARGES-NOT-LINKED INFO-BILLED-IN-PARTS NEVER-CREDITED CREDIT-VOIDED CREDIT-DIFFERS CREDIT-WITHOUT-GRANT INFO-CREDIT-NOT-POSTED".Split(' ')),
        ("Numbers, papers and dates", "LRN-MISSING LRN-MALFORMED LRN-DIFFERS BIRTH-DATE-NOT-POSSIBLE MANY-BORN-ON-ONE-DAY CERTIFICATE-DIFFERS DOCUMENTS-MISSING PAPER-AFTER-BILL DATE-NOT-POSSIBLE INFO-WAITING-FOR-PAPER INFO-PAPER-AFTER-CUT-OFF INFO-BILL-BEFORE-CUT-OFF".Split(' ')),
        ("Not billed yet, and the totals", "NOTHING-BILLED PROGRAMME-NOT-BILLED NOT-BILLED INSTALMENT-NOT-BILLED OVER-SLOTS SUMMARY-DIFFERS INFO-NO-BILLING-YET INFO-NO-SUMMARY".Split(' ')),
        ("Rules that are not settled", "INFO-NOT-SUPPLIED INFO-RULE-UNKNOWN INFO-RULES-UNCONFIRMED".Split(' ')),
    ];

    private static readonly Dictionary<string, (int Order, string Title)> Places = All
        .SelectMany(g => g.Codes.Select(code => (code, g.Title)))
        .Select((c, order) => (c.code, order, c.Title))
        .ToDictionary(c => $"VCH-{c.code}", c => (c.order, c.Title), StringComparer.Ordinal);

    public static int OrderOf(string code) => Places.TryGetValue(code, out (int Order, string Title) place) ? place.Order : int.MaxValue;

    public static string TitleOf(string code) => Places.TryGetValue(code, out (int Order, string Title) place) ? place.Title : "Other";
}
