namespace PhSchool.Rules.Vouchers;

/// <summary>
/// Republic Act No. 12327, Basic Education Voucher Assistance Act, summarised by section in docs/sources.md.
/// The law takes effect 15 days after publication and that date was not checked, so no effective date is given.
/// </summary>
public static class Ra12327
{
    private const string Url = "https://lawphil.net/statutes/repacts/ra2026/ra_12327_2026.html";

    public static readonly RuleSource WhoMayReceive = Section("Sec. 3");
    public static readonly RuleSource PaymentPeriod = Section("Sec. 4");
    public static readonly RuleSource NoWithholding = Section("Sec. 14(a)");
    public static readonly RuleSource FalseClaims = Section("Sec. 14(b)(1)");
    public static readonly RuleSource StartAndContinuing = Section("Sec. 18");

    private static RuleSource Section(string paragraph) => new("RA 12327", paragraph, null, RuleStatus.OfficialText, Url);
}
