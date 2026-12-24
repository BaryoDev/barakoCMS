using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>How much of the year was there to check. A cancelled billing line does not count.</summary>
internal sealed record WhatWasChecked(int Grants, int Billings, int BillingLines, int Enrolments)
{
    public const string NothingBilled = "VCH-NOTHING-BILLED";
    public const string ProgrammeNotBilled = "VCH-PROGRAMME-NOT-BILLED";

    public static WhatWasChecked In(LoadedVouchers loaded)
    {
        var (records, year) = (loaded.Records, loaded.Records.SchoolYear);
        return new WhatWasChecked(
            records.Grants.Count(g => g.SchoolYear == year), loaded.Billings,
            records.BillingLines.Count(l => l.SchoolYear == year && l.Status != BillingLineStatus.Cancelled), records.Enrolments.Count(e => e.SchoolYear == year));
    }

    /// <summary>
    /// The findings of the rules, where a Warning says that there was nothing to check. The rules only note a
    /// programme without a bill, and a list without an error would read as a clean school.
    /// </summary>
    public IReadOnlyList<VoucherFinding> Warn(VoucherRecords records, IReadOnlyList<VoucherFinding> findings)
    {
        var notes = findings.Where(f => f.Code == VoucherCodes.NoBillingYet).ToList();
        List<VoucherFinding> warnings = BillingLines == 0
            ? [Nothing(records, [.. notes.SelectMany(n => n.Records)])]
            : [.. notes.Select(n => n with { Code = ProgrammeNotBilled, Severity = FindingSeverity.Warning, Action = "Enter the bill and its lines, or correct the programme on the grants. Then check again." })];
        var rest = findings.Except(notes).ToList();
        return [.. rest.Where(f => f.Severity == FindingSeverity.Error), .. warnings, .. rest.Where(f => f.Severity != FindingSeverity.Error)];
    }

    private VoucherFinding Nothing(VoucherRecords records, IReadOnlyList<RecordRef> programmes) => new(
        NothingBilled, FindingSeverity.Warning, programmes,
        $"No learner is on a bill for {records.SchoolYear}, so there was nothing to check.",
        $"The year has {Enrolments} enrolment(s), {Grants} grant(s), {Billings} bill(s) and no billing line.",
        "Enter the bills and their lines, then check again. A school that bills no voucher this year has nothing to do.", null);
}
