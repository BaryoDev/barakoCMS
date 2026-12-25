using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <param name="Records">What the rules read.</param>
/// <param name="Billings">The billing statements of the year, those without a line too.</param>
internal sealed record LoadedVouchers(VoucherRecords Records, int Billings);

/// <summary>Everything one school holds that the voucher check reads, for a year and the one before it.</summary>
internal sealed class VoucherLoader(IQuerySession session, SchoolEntries entries)
{
    /// <remarks><c>asOf</c>: The day the check is made for.</remarks>
    public async Task<LoadedVouchers> LoadAsync(Content year, DateOnly asOf, CancellationToken ct)
    {
        var schoolYear = SchoolMapper.ToSchoolYear(year);
        var before = await entries.YearAsync(schoolYear.StartYear - 1, ct);
        Guid[] years = before is null ? [year.Id] : [before.Id, year.Id];

        var enrolmentEntries = await entries.PointingAtAnyAsync(SchoolTypes.Enrolment, "SchoolYear", years, SchoolEntries.MostInASchool, ct);
        var enrolments = await entries.EnrolmentsAsync(enrolmentEntries, ct);
        var enrolmentById = enrolments.ToDictionary(e => Guid.Parse(e.Id));
        var grants = await entries.PointingAtAnyAsync(SchoolTypes.SubsidyGrant, "Enrolment", [.. enrolmentById.Keys], SchoolEntries.MostInASchool, ct);

        var statements = await entries.PointingAtAnyAsync(SchoolTypes.BillingStatement, "SchoolYear", years, SchoolEntries.MostInASchool, ct);
        var lines = await LinesAsync(statements, year, before, ct);
        var programmes = await entries.PointingAtAsync(SchoolTypes.VoucherProgramme, "SchoolYear", year.Id, SchoolEntries.MostPerLearner, ct);

        // A learner a bill names and the school no longer holds is left out here, and the check reports it.
        Guid[] learnerIds = [.. enrolments.Select(e => e.LearnerId).Union(lines.Select(l => l.LearnerId)).Select(Guid.Parse)];
        var learners = await session.LoadManyAsync<Content>(ct, learnerIds);

        Guid[] thisYear = [.. enrolments.Where(e => e.SchoolYear == schoolYear).Select(e => Guid.Parse(e.Id))];
        var ledger = await entries.LedgerAsync([.. thisYear.Select(id => enrolmentById[id])], SchoolEntries.MostInALedgerYear, ct);

        var records = new VoucherRecords(
            schoolYear,
            VoucherMapper.ToProgrammes(schoolYear, programmes, await TermsAsync(programmes, ct)),
            [.. learners.Select(SchoolMapper.ToLearner)],
            enrolments,
            [.. grants.Select(g => VoucherMapper.ToGrant(g, enrolmentById[new EntryReader(g, SchoolTypes.SubsidyGrant).RequiredReference("Enrolment")]))],
            lines)
        {
            Attendance = await entries.MonthlyAttendanceAsync([.. thisYear.Select(id => enrolmentById[id])], ct),
            // A school that keeps no accounts here has not supplied them, which is not the same as having charged nobody.
            Charges = ledger.Count == 0 ? null : VoucherMapper.ToCharges(ledger, await entries.FeesAsync(ledger, ct)),
            SubsidyCredits = ledger.Count == 0 ? null : VoucherMapper.ToSubsidyCredits(ledger),
            SubsidyPayments = ledger.Count == 0 ? null : VoucherMapper.ToSubsidyPayments(ledger),
            Documents = await DocumentsAsync(learnerIds, ct),
            Slots = await SlotsAsync(schoolYear, programmes, ct),
            BillingSummary = await SummaryAsync([.. statements.Where(s => PointsAt(s, year))], ct),
            TransferRecords = await TransfersAsync(learnerIds, [.. enrolmentEntries.Where(e => new EntryReader(e, SchoolTypes.Enrolment).RequiredReference("SchoolYear") == year.Id)], ct),
            Receivables = [.. statements.Where(s => PointsAt(s, year) && (HasLines(s, lines) || new EntryReader(s, SchoolTypes.BillingStatement).Date("PaidOn") is not null)).Select(VoucherMapper.ToReceivable)],
            CheckedPairs = VoucherMapper.ToCheckedPairs(learners),
            AsOf = asOf,
            YearEndsOn = new EntryReader(year, SchoolTypes.SchoolYear).Date("EndsOn"),
        };
        return new LoadedVouchers(records, statements.Count(s => PointsAt(s, year)));
    }

    private async Task<IReadOnlyList<VoucherBillingLine>> LinesAsync(IReadOnlyList<Content> statements, Content year, Content? before, CancellationToken ct)
    {
        var byId = statements.ToDictionary(s => s.Id);
        var lines = await entries.PointingAtAnyAsync(SchoolTypes.BillingLine, "Statement", [.. byId.Keys], SchoolEntries.MostInASchool, ct);
        return
        [
            .. from line in lines
               let statement = byId[new EntryReader(line, SchoolTypes.BillingLine).RequiredReference("Statement")]
               select VoucherMapper.ToBillingLine(line, statement, SchoolMapper.ToSchoolYear(PointsAt(statement, year) ? year : before!)),
        ];
    }

    private Task<IReadOnlyList<Content>> TermsAsync(IReadOnlyList<Content> programmes, CancellationToken ct) =>
        entries.PointingAtAnyAsync(SchoolTypes.ProgrammeTerm, "Programme", [.. programmes.Select(p => p.Id)], SchoolEntries.MostInASection, ct);

    private async Task<IReadOnlyList<DocumentOnFile>?> DocumentsAsync(Guid[] learners, CancellationToken ct)
    {
        var documents = await entries.PointingAtAnyAsync(SchoolTypes.LearnerDocument, "Learner", learners, SchoolEntries.MostInALedgerYear, ct);
        return documents.Count == 0 ? null : VoucherMapper.ToDocumentsOnFile(documents, await entries.TargetsAsync(documents, "SchoolYear", ct));
    }

    private async Task<IReadOnlyList<SlotAllotment>?> SlotsAsync(SchoolYear year, IReadOnlyList<Content> programmes, CancellationToken ct)
    {
        var codes = programmes.ToDictionary(p => p.Id, p => VoucherMapper.ProgrammeId(new EntryReader(p, SchoolTypes.VoucherProgramme).RequiredText("Code")));
        var slots = await entries.PointingAtAnyAsync(SchoolTypes.SlotAllotment, "Programme", [.. codes.Keys], SchoolEntries.MostInASection, ct);
        return slots.Count == 0
            ? null
            : [.. slots.Select(s => new EntryReader(s, SchoolTypes.SlotAllotment)).Select(s => new SlotAllotment(
                codes[s.RequiredReference("Programme")], year, s.Int("GradeLevel") is null ? null : s.RequiredGradeLevel("GradeLevel"), s.RequiredInt("Slots")))];
    }

    /// <summary>Null, which is "not supplied", when there is a bill and no summary. A school without a bill has none to give.</summary>
    private async Task<IReadOnlyList<BillingSummaryLine>?> SummaryAsync(IReadOnlyList<Content> statements, CancellationToken ct)
    {
        var byId = statements.ToDictionary(s => s.Id);
        var rows = await entries.PointingAtAnyAsync(SchoolTypes.BillingSummaryLine, "Statement", [.. byId.Keys], SchoolEntries.MostInASchool, ct);
        return rows.Count == 0 && statements.Count > 0
            ? null
            : [.. rows.Select(r => VoucherMapper.ToSummaryLine(r, byId[new EntryReader(r, SchoolTypes.BillingSummaryLine).RequiredReference("Statement")]))];
    }

    /// <summary>
    /// Null, which is "not supplied", when there is no record and some learner of the year may have come from
    /// another school. With no such learner there is no record to ask for.
    /// </summary>
    private async Task<IReadOnlyList<TransferRecord>?> TransfersAsync(Guid[] learners, IEnumerable<Content> enrolments, CancellationToken ct)
    {
        var records = await entries.PointingAtAnyAsync(SchoolTypes.TransferRecord, "Learner", learners, SchoolEntries.MostInASchool, ct);
        var expected = enrolments
            .Select(e => new EntryReader(e, SchoolTypes.Enrolment).RequiredChoice("Origin", Choices.Origins))
            .Any(o => o is LearnerOrigin.TransferredIn or LearnerOrigin.Returning);
        return records.Count == 0 && expected ? null : [.. records.Select(VoucherMapper.ToTransferRecord)];
    }

    private static bool PointsAt(Content statement, Content year) =>
        new EntryReader(statement, SchoolTypes.BillingStatement).RequiredReference("SchoolYear") == year.Id;

    private static bool HasLines(Content statement, IEnumerable<VoucherBillingLine> lines) =>
        lines.Any(l => l.BillingId == statement.Id.ToString() && l.Status != BillingLineStatus.Cancelled);
}
