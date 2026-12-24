using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>Entries to the records the voucher check works on.</summary>
internal static class VoucherMapper
{
    /// <summary>A programme goes by its code everywhere, and people type a code in either case.</summary>
    public static string ProgrammeId(string code) => code.Trim().ToLowerInvariant();

    /// <summary>The starting table for its year with what the school entered on top.</summary>
    /// <param name="year">The school year the check is for.</param>
    /// <param name="programmes">The programmes entered for that year.</param>
    /// <param name="terms">Every term of those programmes.</param>
    public static IReadOnlyList<VoucherProgramme> ToProgrammes(SchoolYear year, IReadOnlyList<Content> programmes, IReadOnlyList<Content> terms)
    {
        var table = VoucherProgrammeTable.For2027().Where(p => p.SchoolYear == year).ToDictionary(p => p.Id);
        var rows = terms.Select(t => new EntryReader(t, SchoolTypes.ProgrammeTerm)).ToLookup(t => t.RequiredReference("Programme"));
        foreach (var read in programmes.Select(p => new EntryReader(p, SchoolTypes.VoucherProgramme)))
        {
            var id = ProgrammeId(read.RequiredText("Code"));
            var name = read.RequiredText("Name");
            var start = table.TryGetValue(id, out var known) ? known with { Name = name } : new VoucherProgramme(id, name, year);
            table[id] = ProgrammeTerms.Apply(start, rows[read.EntryId]);
        }

        return [.. table.Values];
    }

    /// <param name="entry">The grant.</param>
    /// <param name="enrolment">The enrolment it points at, which says whose it is and for which year.</param>
    public static VoucherGrant ToGrant(Content entry, Enrolment enrolment)
    {
        var read = new EntryReader(entry, SchoolTypes.SubsidyGrant);
        return new VoucherGrant(
            entry.Id.ToString(), enrolment.LearnerId, ProgrammeId(read.RequiredText("Program")), enrolment.SchoolYear, read.Text("CertificateNumber"),
            read.RequiredPesos("Amount"), read.RequiredChoice("Status", Choices.GrantStatuses), read.Date("EndedOn"), read.Date("AwardedOn"));
    }

    /// <param name="entry">The line.</param>
    /// <param name="statement">The billing statement it points at.</param>
    /// <param name="year">The school year of the statement.</param>
    public static VoucherBillingLine ToBillingLine(Content entry, Content statement, SchoolYear year)
    {
        var read = new EntryReader(entry, SchoolTypes.BillingLine);
        var bill = new EntryReader(statement, SchoolTypes.BillingStatement);
        return new VoucherBillingLine(
            entry.Id.ToString(), statement.Id.ToString(), ProgrammeId(bill.RequiredText("Program")), read.RequiredReference("Learner").ToString(), year,
            read.Text("Lrn"), read.Text("CertificateNumber"), read.RequiredGradeLevel("GradeLevel"), read.RequiredPesos("Amount"),
            read.RequiredChoice("Status", Choices.BillingStatuses), bill.Int("Instalment"), read.Pesos("ReceivedAmount"), read.Date("ReceivedOn"));
    }

    public static BillingReceivable ToReceivable(Content statement)
    {
        var read = new EntryReader(statement, SchoolTypes.BillingStatement);
        return new BillingReceivable(statement.Id.ToString(), ProgrammeId(read.RequiredText("Program")), read.Date("DocumentsCompleteOn"), read.Date("PaidOn"), read.Date("BilledOn"));
    }

    /// <param name="entry">The summary line.</param>
    /// <param name="statement">The billing statement it points at, which says for which programme.</param>
    public static BillingSummaryLine ToSummaryLine(Content entry, Content statement)
    {
        var read = new EntryReader(entry, SchoolTypes.BillingSummaryLine);
        var programme = new EntryReader(statement, SchoolTypes.BillingStatement).RequiredText("Program");
        return new BillingSummaryLine(
            statement.Id.ToString(), ProgrammeId(programme), read.RequiredGradeLevel("GradeLevel"), read.RequiredInt("Learners"), read.RequiredPesos("Total"));
    }

    public static TransferRecord ToTransferRecord(Content entry)
    {
        var read = new EntryReader(entry, SchoolTypes.TransferRecord);
        return new TransferRecord(
            entry.Id.ToString(), read.RequiredReference("Learner").ToString(), read.RequiredText("OtherSchoolId"),
            new SchoolYear(read.RequiredInt("LastSchoolYear")), read.RequiredGradeLevel("GradeLevel"),
            read.Text("Program") is { } programme ? ProgrammeId(programme) : null, read.YesNo("BilledThere"));
    }

    /// <summary>The pairs somebody compared. One without a name or a day beside it does not count.</summary>
    public static IReadOnlyList<TwoChildren> ToCheckedPairs(IEnumerable<Content> learners) =>
    [
        .. from learner in learners
           let read = new EntryReader(learner, SchoolTypes.Learner)
           let other = read.Reference("NotTheSameAs")
           let compared = read.Date("ComparedOn")
           where other is not null && compared is not null && !string.IsNullOrWhiteSpace(read.Text("ComparedBy"))
           select new TwoChildren(learner.Id.ToString(), other.Value.ToString(), compared.Value),
    ];

    /// <summary>The papers held, and the waived ones marked, because a waived paper is not held whatever the enrolment rules make of the waiver.</summary>
    public static IReadOnlyList<DocumentOnFile> ToDocumentsOnFile(IEnumerable<Content> documents, IReadOnlyDictionary<Guid, Content> years) =>
    [
        .. documents
            .Select(d => new EntryReader(d, SchoolTypes.LearnerDocument))
            .Where(d => d.RequiredText("Status") is "received" or "waived")
            .Select(d => new DocumentOnFile(
                d.RequiredReference("Learner").ToString(),
                d.RequiredText("Kind"),
                d.Reference("SchoolYear") is { } year ? SchoolMapper.ToSchoolYear(years[year]) : null,
                d.Date("ReceivedOn"),
                IsWaived: d.RequiredText("Status") == "waived")),
    ];

    /// <summary>What each learner was charged and paid in the year, voided entries left out.</summary>
    /// <param name="ledger">The year's entries.</param>
    /// <param name="fees">The fee schedule lines the charges point at.</param>
    public static IReadOnlyList<LearnerCharges> ToCharges(IReadOnlyList<PostedEntry> ledger, IReadOnlyDictionary<Guid, Content> fees)
    {
        var tuition = fees.Values
            .Where(f => new EntryReader(f, SchoolTypes.FeeScheduleLine).RequiredText("Category") == "tuition")
            .Select(f => f.Id)
            .ToHashSet();
        var feeOf = ledger.ToDictionary(p => p.Entry.Id, p => p.Fee);
        return [.. ledger.GroupBy(p => (p.Entry.LearnerId, p.Entry.SchoolYear)).Select(OfLearner).Where(c => c.Tuition + c.OtherFees + c.NotLinkedToAFee > Centavos.Zero)];

        LearnerCharges OfLearner(IGrouping<(string Learner, SchoolYear Year), PostedEntry> own)
        {
            List<LedgerEntry> live = [.. Statements.LiveEntries(own.Select(p => p.Entry))];
            return new LearnerCharges(
                own.Key.Learner,
                own.Key.Year,
                Sum(live, e => e.Kind == LedgerEntryKind.Charge && IsTuition(e)),
                Sum(live, e => e.Kind == LedgerEntryKind.Charge && feeOf[e.Id] is not null && !IsTuition(e)),
                Sum(live, e => e.Kind == LedgerEntryKind.Discount),
                Sum(live, e => e.Kind == LedgerEntryKind.Payment && e.SubsidyCode is null)
                    - Sum(live, e => e.Kind == LedgerEntryKind.Refund && e.SubsidyCode is null))
            {
                NotLinkedToAFee = Sum(live, e => e.Kind == LedgerEntryKind.Charge && feeOf[e.Id] is null),
            };
        }

        bool IsTuition(LedgerEntry entry) => feeOf[entry.Id] is { } fee && tuition.Contains(fee);
    }

    /// <summary>Every credit, and each reversal of one as a negative amount, so the check can tell a credit taken back from one never posted.</summary>
    public static IReadOnlyList<SubsidyCredit> ToSubsidyCredits(IReadOnlyList<PostedEntry> ledger)
    {
        var credits = ledger.Select(p => p.Entry).Where(e => e.Kind == LedgerEntryKind.SubsidyCredit).ToDictionary(e => e.Id);
        var reversals = ledger.Select(p => p.Entry).Where(e => e.Kind == LedgerEntryKind.Void && credits.ContainsKey(e.VoidsEntryId!));
        return
        [
            .. credits.Values.Select(e => Of(e.Id, e, e.Amount)),
            .. reversals.Select(e => Of(e.Id, credits[e.VoidsEntryId!], -e.Amount)),
        ];

        static SubsidyCredit Of(string id, LedgerEntry credit, Centavos amount) =>
            new(id, credit.LearnerId, ProgrammeId(credit.SubsidyCode!), credit.SchoolYear, amount);
    }

    /// <summary>What the programmes paid into the accounts. What went back to them, and what was voided, has the other sign.</summary>
    public static IReadOnlyList<SubsidyPayment> ToSubsidyPayments(IReadOnlyList<PostedEntry> ledger)
    {
        var moved = ledger.Select(p => p.Entry)
            .Where(e => e.Kind is LedgerEntryKind.Payment or LedgerEntryKind.Refund && e.SubsidyCode is not null)
            .ToDictionary(e => e.Id);
        var voids = ledger.Select(p => p.Entry).Where(e => e.Kind == LedgerEntryKind.Void && moved.ContainsKey(e.VoidsEntryId!));
        return
        [
            .. moved.Values.Select(e => Of(e, e, isBack: e.Kind == LedgerEntryKind.Refund, null)),
            .. voids.Select(e => Of(e, moved[e.VoidsEntryId!], isBack: moved[e.VoidsEntryId!].Kind == LedgerEntryKind.Payment, e.VoidsEntryId)),
        ];

        static SubsidyPayment Of(LedgerEntry entry, LedgerEntry payment, bool isBack, string? voids) => new(
            entry.Id, payment.LearnerId, ProgrammeId(payment.SubsidyCode!), payment.SchoolYear, isBack ? -entry.Amount : entry.Amount, entry.Date, voids);
    }

    private static Centavos Sum(IEnumerable<LedgerEntry> entries, Func<LedgerEntry, bool> which) =>
        entries.Where(which).Aggregate(Centavos.Zero, (sum, e) => sum + e.Amount);
}
