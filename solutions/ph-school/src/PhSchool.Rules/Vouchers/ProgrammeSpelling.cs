namespace PhSchool.Rules.Vouchers;

/// <summary>Gives every record the spelling of the programme id used in the programme table, so "ESC " is "esc".</summary>
internal static class ProgrammeSpelling
{
    public static VoucherRecords Settle(VoucherRecords records)
    {
        Dictionary<string, string> spelling = records.Programmes.Select(p => p.Id)
            .Concat(
                records.BillingLines.Select(l => l.ProgrammeId)
                    .Concat(records.Grants.Select(g => g.ProgrammeId))
                    .Concat((records.SubsidyCredits ?? []).Select(c => c.ProgrammeId))
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal))
            .GroupBy(id => id.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        string Of(string id) => spelling.GetValueOrDefault(id.Trim(), id);
        return records with
        {
            Grants = [.. records.Grants.Select(g => g with { ProgrammeId = Of(g.ProgrammeId) })],
            BillingLines = [.. records.BillingLines.Select(l => l with { ProgrammeId = Of(l.ProgrammeId) })],
            SubsidyCredits = records.SubsidyCredits?.Select(c => c with { ProgrammeId = Of(c.ProgrammeId) }).ToList(),
            BillingSummary = records.BillingSummary?.Select(s => s with { ProgrammeId = Of(s.ProgrammeId) }).ToList(),
            Slots = records.Slots?.Select(s => s with { ProgrammeId = Of(s.ProgrammeId) }).ToList(),
            TransferRecords = records.TransferRecords?.Select(t => t with { ProgrammeId = t.ProgrammeId is null ? null : Of(t.ProgrammeId) }).ToList(),
            Receivables = records.Receivables?.Select(r => r with { ProgrammeId = Of(r.ProgrammeId) }).ToList(),
        };
    }

    public static bool Same(string a, string b) => a.Trim().Equals(b.Trim(), StringComparison.OrdinalIgnoreCase);
}
