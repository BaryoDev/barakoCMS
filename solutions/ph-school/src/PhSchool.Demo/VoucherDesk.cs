using System.Globalization;
using PhSchool.Rules;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;
using AttendanceMonth = PhSchool.Rules.Vouchers.MonthlyAttendance;

namespace PhSchool.Demo;

/// <summary>Hands the school's records to the voucher check, and words the answer for the page.</summary>
internal static class VoucherDesk
{
    public const string Programme = VoucherProgrammeTable.Esc;

    public static VoucherReport Check(DemoState state, string plantedCode)
    {
        PlantedMistake? planted = PlantedMistakes.All.FirstOrDefault(m => m.Code == plantedCode);
        VoucherRecords records = Records(state);
        if (planted is not null)
        {
            records = planted.Plant(records);
        }

        // A planted case may change a name, so the names come from the records that were checked.
        DemoState named = state with { Learners = records.Learners };
        IEnumerable<VoucherFinding> found = VoucherCheck.Run(records).OrderBy(f => VoucherGroups.OrderOf(f.Code));
        return new VoucherReport(
            [.. PlantedMistakes.All.Select(m => new MistakeChoice(m.Code, m.Label, m.Group))],
            planted is null ? null : WithNames(planted.What, state),
            records.Receivables is [{ BilledOn: { } sent }, ..] ? $"The bill sent on {Say.Day(sent)}" : "The draft bill",
            [.. records.BillingLines.Select(l => Row(named, l))],
            Total(records.BillingLines.Select(l => l.Amount)),
            records.BillingLines.Any(l => l.ReceivedAmount is not null) ? Total(records.BillingLines.Select(l => l.ReceivedAmount ?? Centavos.Zero)) : null,
            Say.Day(state.VoucherBook.CutOff),
            [.. found.Select(f => Word(f, named))]);

        static string Total(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, amount) => sum + amount).ToString();
    }

    public static VoucherRecords Records(DemoState state)
    {
        VoucherBook book = state.VoucherBook;
        SchoolYear year = state.Section.SchoolYear;
        IReadOnlyList<LedgerEntry> live = [.. Statements.LiveEntries(state.Ledger.Where(e => e.SchoolYear == year))];
        return new VoucherRecords(year, Programmes(book), state.Learners, state.Enrolments, book.Grants, book.Lines)
        {
            Attendance = Attendance(state),
            Charges = [.. live.GroupBy(e => e.LearnerId).Select(own => Charges(state, own.Key, [.. own]))],
            SubsidyCredits = Credits(state.Ledger, year),
            Documents = [.. state.Files.SelectMany(f => Papers(f, year, book.Grants.Any(g => g.LearnerId == f.LearnerId)))],
            BillingSummary = book.Summary,
            Slots = [new SlotAllotment(Programme, year, state.Section.GradeLevel, book.Slots)],
            Receivables = [],
            AsOf = state.Today,
        };
    }

    /// <summary>A credit that was taken back goes in with its reversal, or the check would think it was never posted.</summary>
    private static List<SubsidyCredit> Credits(IReadOnlyList<LedgerEntry> ledger, SchoolYear year)
    {
        HashSet<string> credits = [.. ledger.Where(e => e.Kind == LedgerEntryKind.SubsidyCredit && e.SchoolYear == year).Select(e => e.Id)];
        return
        [
            .. ledger.Where(e => credits.Contains(e.Id) || (e.VoidsEntryId is string target && credits.Contains(target)))
                .Select(e => new SubsidyCredit(
                    e.Id.Replace("learner-", "", StringComparison.Ordinal), e.LearnerId, Programme, year, e.VoidsEntryId is null ? e.Amount : -e.Amount)),
        ];
    }

    /// <summary>Adds a new grantee to the grants, the draft bill and its summary.</summary>
    public static VoucherBook AddGrantee(VoucherBook book, Learner learner, Section section, Centavos amount)
    {
        string number = learner.Id[(learner.Id.LastIndexOf('-') + 1)..];
        string certificate = $"SAMPLE-{100 + int.Parse(number, CultureInfo.InvariantCulture)}";
        return Summarise(book with
        {
            Grants = [.. book.Grants, new VoucherGrant($"grant-{number}", learner.Id, Programme, section.SchoolYear, certificate, amount, GrantStatus.Active)],
            Lines =
            [
                .. book.Lines,
                new VoucherBillingLine($"line-{number}", "bill-1", Programme, learner.Id, section.SchoolYear, learner.Lrn, certificate, section.GradeLevel, amount, BillingLineStatus.Draft),
            ],
        });
    }

    private static VoucherBook Summarise(VoucherBook book) => book with
    {
        Summary =
        [
            .. book.Lines.GroupBy(l => (l.BillingId, l.ProgrammeId, l.GradeLevel))
                .Select(g => new BillingSummaryLine(g.Key.BillingId, g.Key.ProgrammeId, g.Key.GradeLevel, g.Count(), g.Aggregate(Centavos.Zero, (sum, l) => sum + l.Amount))),
        ],
    };

    /// <summary>The starting table as it is, plus a made-up cut-off. As an assumption it can cause a warning, never an error.</summary>
    private static List<VoucherProgramme> Programmes(VoucherBook book) =>
    [
        .. VoucherProgrammeTable.For2027().Select(p => p.Id != Programme ? p : p with
        {
            CutOffs = PolicyValue<IReadOnlyList<BillingCutOff>>.Assumed([new BillingCutOff(null, book.CutOff)], "Made up for this page."),
        }),
    ];

    private static List<AttendanceMonth> Attendance(DemoState state) =>
    [
        .. from month in state.Days.Select(d => new DateOnly(d.Date.Year, d.Date.Month, 1)).Distinct()
           from row in AttendanceMonths.View(state, month.ToString("yyyy-MM", CultureInfo.InvariantCulture)).Rows
           select new AttendanceMonth(row.LearnerId, state.Section.SchoolYear, month, row.DaysRegistered, (int)row.Present),
    ];

    private static LearnerCharges Charges(DemoState state, string learnerId, LedgerEntry[] own)
    {
        string tuition = state.Policy.Fees.Lines.First(l => l.Code == "TUITION").Name;
        return new LearnerCharges(
            learnerId,
            state.Section.SchoolYear,
            Total(e => e.Kind == LedgerEntryKind.Charge && e.Description == tuition),
            Total(e => e.Kind == LedgerEntryKind.Charge && e.Description != tuition),
            Total(e => e.Kind == LedgerEntryKind.Discount),
            Total(e => e.Kind == LedgerEntryKind.Payment && e.SubsidyCode is null) - Total(e => e.Kind == LedgerEntryKind.Refund && e.SubsidyCode is null));

        Centavos Total(Func<LedgerEntry, bool> which) => own.Where(which).Aggregate(Centavos.Zero, (sum, e) => sum + e.Amount);
    }

    /// <summary>A voucher is taken in only with its own three papers. The report card is the one the enrolment desk received.</summary>
    private static IEnumerable<DocumentOnFile> Papers(LearnerFile file, SchoolYear year, bool hasGrant)
    {
        if (file.Documents.Contains("CARD"))
        {
            yield return new DocumentOnFile(file.LearnerId, "previous-report-card", year);
        }

        if (hasGrant)
        {
            yield return new DocumentOnFile(file.LearnerId, "proof-of-citizenship", null);
            yield return new DocumentOnFile(file.LearnerId, "proof-of-income-class", null);
            yield return new DocumentOnFile(file.LearnerId, "signed-grant-form", year);
        }
    }

    private static VoucherRow Row(DemoState state, VoucherBillingLine line) => new(
        WithNames($"Line {line.Id}", state),
        WithNames(line.LearnerId, state),
        line.CertificateNumber ?? "",
        line.Amount.ToString(),
        Accounts.Statement(state, line.LearnerId).Totals.SubsidyCredits.ToString(),
        line.ReceivedAmount?.ToString());

    private static Finding Word(VoucherFinding finding, DemoState state) => new(
        finding.Code,
        VoucherGroups.TitleOf(finding.Code),
        finding.Severity,
        WithNames(finding.Problem, state),
        WithNames(finding.Evidence, state),
        WithNames(finding.Action, state),
        RestsOn(finding.Rule, finding.Severity));

    private static string? RestsOn(RuleSource? rule, FindingSeverity severity) => rule switch
    {
        null when severity == FindingSeverity.Info => null,
        null => "The school's own records. They do not agree, so no outside rule is needed.",
        { Status: RuleStatus.OfficialText } => $"{rule.Instrument}, {rule.Paragraph}. Read in the law itself.",
        { Status: RuleStatus.SchoolPolicy } => $"{rule.Instrument}. The school decides this.",
        _ when severity == FindingSeverity.Info => "No official text read yet.",
        _ => "An assumption. No official text read yet, so this is a warning at most.",
    };

    /// <summary>The rules write record ids only. The longest id goes first, because learner-1 is inside learner-11.</summary>
    private static string WithNames(string text, DemoState state)
    {
        IReadOnlyDictionary<string, string> names = Namesakes.TellApart(state.Learners.Select(l => new Namesakes.Shown(l.Id, PersonNames.Display(l), l.BirthDate, l.Lrn)), id => id.Replace("learner-", "record ", StringComparison.Ordinal));
        foreach (Learner learner in state.Learners.DistinctBy(l => l.Id).OrderByDescending(l => l.Id.Length))
        {
            string name = names[learner.Id];
            text = text
                .Replace($"billed learner {learner.Id}", name, StringComparison.Ordinal)
                .Replace($"Learner {learner.Id}", name, StringComparison.Ordinal)
                .Replace($"learner {learner.Id}", name, StringComparison.Ordinal)
                .Replace(learner.Id, name, StringComparison.Ordinal);
        }

        return text
            .Replace($"The programme {Programme}", "ESC", StringComparison.Ordinal)
            .Replace($"programme {Programme}", "ESC", StringComparison.Ordinal)
            .Replace($"under {Programme}", "under ESC", StringComparison.Ordinal)
            .Replace($"section {state.Section.Id}", $"section {state.Section.Name}", StringComparison.Ordinal)
            .Replace("programme", "program", StringComparison.Ordinal)
            .Replace("line-3-again", "7", StringComparison.Ordinal)
            .Replace("enrolment-3-again", "another one", StringComparison.Ordinal)
            .Replace(" line-", " ", StringComparison.Ordinal)
            .Replace(" grant-", " grant ", StringComparison.Ordinal)
            .Replace("rant grant ", "rant ", StringComparison.Ordinal)
            .Replace(" bill-", " ", StringComparison.Ordinal)
            .Replace(" enrolment-", " ", StringComparison.Ordinal)
            .Replace(" for esc", " for ESC", StringComparison.Ordinal)
            .Replace("..", ".", StringComparison.Ordinal);
    }
}
