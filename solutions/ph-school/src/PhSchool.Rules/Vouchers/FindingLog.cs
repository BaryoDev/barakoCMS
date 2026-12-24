using System.Globalization;

namespace PhSchool.Rules.Vouchers;

/// <summary>Collects findings, and is the one place that keeps an unconfirmed rule from becoming an Error.</summary>
internal sealed class FindingLog
{
    private readonly List<VoucherFinding> _findings = [];
    private readonly SortedDictionary<(string Programme, string Label), (PolicyValue Rule, HashSet<RecordRef> Records)> _undecided = [];

    public void Add(
        string code,
        FindingSeverity severity,
        IEnumerable<RecordRef> records,
        string problem,
        string evidence,
        string action,
        RuleSource? source = null) =>
        _findings.Add(new VoucherFinding(code, severity, Sorted(records), problem, evidence, action, source));

    /// <summary>For a finding that rests on a programme setting. It is a Warning at most unless the setting is official.</summary>
    public void AddByRule(
        string code,
        PolicyValue rule,
        string label,
        IEnumerable<RecordRef> records,
        string problem,
        string evidence,
        string action,
        FindingSeverity severity = FindingSeverity.Error)
    {
        bool capped = severity == FindingSeverity.Error && !rule.MaySupportAnError;
        Add(code, capped ? FindingSeverity.Warning : severity, records, problem, evidence + Doubt(rule, label), action, rule.Source);
    }

    /// <summary>Notes that a rule was needed for these records and is not known. Each rule is reported once.</summary>
    public void Undecided(string programmeId, PolicyValue rule, string label, IEnumerable<RecordRef> records)
    {
        if (!_undecided.TryGetValue((programmeId, label), out (PolicyValue Rule, HashSet<RecordRef> Records) entry))
        {
            entry = (rule, []);
            _undecided[(programmeId, label)] = entry;
        }

        entry.Records.UnionWith(records);
    }

    public IReadOnlyList<VoucherFinding> Finish()
    {
        foreach (((string programme, string label), (PolicyValue rule, HashSet<RecordRef> records)) in _undecided)
        {
            Add(
                VoucherCodes.RuleUnknown,
                FindingSeverity.Info,
                records.Append(Ref.Programme(programme)),
                $"The {label} of programme {programme} is not known, so nothing was checked against it.",
                records.Count == 0 ? rule.Note : $"{rule.Note} It matters for {Text.Count(records.Count, "record")} listed here.",
                "Enter it once you have the official text.",
                rule.Source);
        }

        return
        [
            .. _findings
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.Rule == Ra12327.FalseClaims ? 0 : 1)
                .ThenBy(f => f.Code, StringComparer.Ordinal)
                .ThenBy(f => string.Join('\n', f.Records.Select(r => r.Id)), StringComparer.Ordinal)
                .ThenBy(f => f.Message, StringComparer.Ordinal),
        ];
    }

    private static string Doubt(PolicyValue rule, string label) => rule.Source.Status switch
    {
        RuleStatus.Assumption => $" The {label} used here is an assumption that nobody has confirmed.",
        RuleStatus.SecondarySource => $" The {label} used here comes from a secondary source, not from the order itself.",
        _ => string.Empty,
    };

    private static List<RecordRef> Sorted(IEnumerable<RecordRef> records) =>
        [.. records.Distinct().OrderBy(r => r.Kind).ThenBy(r => r.Id, StringComparer.Ordinal)];
}

internal static class Ref
{
    public static RecordRef Programme(string id) => new(RecordKind.Programme, id);

    public static RecordRef Learner(string id) => new(RecordKind.Learner, id);

    public static RecordRef Billing(string id) => new(RecordKind.Billing, id);

    public static RecordRef Grant(VoucherGrant grant) => new(RecordKind.Grant, grant.Id);

    public static RecordRef Transfer(TransferRecord record) => new(RecordKind.TransferRecord, record.Id);

    public static IEnumerable<RecordRef> Lines(IEnumerable<VoucherBillingLine> lines) =>
        lines.Select(l => new RecordRef(RecordKind.BillingLine, l.Id));

    public static IEnumerable<RecordRef> Enrolments(IEnumerable<Model.Enrolment> enrolments) =>
        enrolments.Select(e => new RecordRef(RecordKind.Enrolment, e.Id));

    public static IEnumerable<RecordRef> Payments(IEnumerable<SubsidyPayment> payments) =>
        payments.Select(p => new RecordRef(RecordKind.SubsidyPayment, p.Id));

    public static IEnumerable<RecordRef> Case(LearnerCase learner) => Lines(learner.Lines).Append(Learner(learner.LearnerId));

    public static IEnumerable<RecordRef> Cases(IEnumerable<LearnerCase> learners) => learners.SelectMany(Case);
}

internal static class Text
{
    private const int Shown = 10;

    public static string Ids(IEnumerable<string> ids)
    {
        List<string> all = [.. ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return List(all);
    }

    /// <summary>A name is written "Last, First", so a comma cannot stand between two of them.</summary>
    public static string List(IReadOnlyList<string> all, int most = Shown) => all.Count switch
    {
        0 => string.Empty,
        1 => all[0],
        _ when all.Count > most => $"{string.Join("; ", all.Take(most))} and {all.Count - most} more",
        _ => $"{string.Join("; ", all.SkipLast(1))} and {all[^1]}",
    };

    /// <summary>The noun and the ids, as in "line a" or "lines a and b".</summary>
    public static string Named(string noun, IEnumerable<string> ids)
    {
        List<string> all = [.. ids.Distinct(StringComparer.Ordinal)];
        return $"{noun}{(all.Count == 1 ? string.Empty : "s")} {Ids(all)}";
    }

    public static string Lines(IEnumerable<VoucherBillingLine> lines) => Named("line", lines.Select(l => l.Id));

    public static string LinesFirst(IEnumerable<VoucherBillingLine> lines) => Named("Line", lines.Select(l => l.Id));

    public static string Count(int number, string noun) => $"{number} {noun}{(number == 1 ? string.Empty : "s")}";

    /// <summary>The verb that fits the number, "is" or "are" unless others are given.</summary>
    public static string Verb(int number, string one = "is", string many = "are") => number == 1 ? one : many;

    /// <summary>Papers are kept under a short code with hyphens.</summary>
    public static string Paper(string kind) => kind.Trim().Replace('-', ' ').Replace('_', ' ');

    public static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string Month(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}
