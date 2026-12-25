using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>How much of the year was there to check. A cancelled billing line does not count.</summary>
internal sealed record WhatWasChecked(int Grants, int Billings, int BillingLines, int Enrolments)
{
    public const string NothingBilled = "VCH-NOTHING-BILLED";

    public static WhatWasChecked In(LoadedVouchers loaded)
    {
        var (records, year) = (loaded.Records, loaded.Records.SchoolYear);
        return new WhatWasChecked(
            records.Grants.Count(g => g.SchoolYear == year), loaded.Billings,
            records.BillingLines.Count(l => l.SchoolYear == year && l.Status != BillingLineStatus.Cancelled), records.Enrolments.Count(e => e.SchoolYear == year));
    }

    /// <summary>
    /// The findings of the rules, where a Warning says that there was nothing to check. The rules only note a
    /// programme without a bill, and a list without an error would read as a clean school. Until the days to make a bill
    /// after the first cut-off are over, and in a school with no grant and no bill, nothing is late, so it stays a note.
    /// </summary>
    public IReadOnlyList<VoucherFinding> Warn(VoucherRecords records, IReadOnlyList<VoucherFinding> findings)
    {
        var notes = findings.Where(f => f.Code is VoucherCodes.NoBillingYet or VoucherCodes.ProgrammeNotBilled).ToList();
        List<VoucherFinding> warnings = BillingLines == 0
            ? [Nothing(records, notes)]
            : [.. notes.Select(n => n.Severity == FindingSeverity.Warning || IsStillEarly(records, n) ? n : n with { Code = VoucherCodes.ProgrammeNotBilled, Severity = FindingSeverity.Warning, Action = "Enter the bill and its lines, or correct the programme on the grants. Then check again." })];
        var rest = findings.Except(notes).ToList();
        return [.. rest.Where(f => f.Severity == FindingSeverity.Error), .. warnings.Where(w => w.Severity == FindingSeverity.Warning), .. rest.Where(f => f.Severity == FindingSeverity.Warning), .. warnings.Where(w => w.Severity == FindingSeverity.Info), .. rest.Where(f => f.Severity == FindingSeverity.Info)];
    }

    private static bool IsStillEarly(VoucherRecords records, VoucherFinding note) => note.Records.All(r =>
        records.Programmes.FirstOrDefault(p => p.Id == r.Id && p.SchoolYear == records.SchoolYear)?.CutOffs is { IsKnown: true, Value.Count: > 0 } cutOffs
        && records.AsOf <= cutOffs.Value.Min(c => c.On).AddDays(records.Settings.DaysToBill.Value));

    private bool IsNothingToBill(VoucherRecords records, List<VoucherFinding> notes) =>
        (Grants == 0 && Billings == 0) || (notes.Count > 0 && notes.TrueForAll(n => IsStillEarly(records, n)));

    private static string Count(int number, string noun) => $"{number} {noun}{(number == 1 ? string.Empty : "s")}";

    private VoucherFinding Nothing(VoucherRecords records, List<VoucherFinding> notes) => new(
        NothingBilled,
        IsNothingToBill(records, notes) ? FindingSeverity.Info : FindingSeverity.Warning,
        [.. notes.SelectMany(n => n.Records)],
        $"No learner is on a bill for {records.SchoolYear}, so there was nothing to check.",
        $"The year has {Count(Enrolments, "enrolment")}, {Count(Grants, "grant")}, {Count(Billings, "bill")} and no billing line.",
        "Enter the bills and their lines, then check again. A school that bills no voucher this year has nothing to do.", null);
}
