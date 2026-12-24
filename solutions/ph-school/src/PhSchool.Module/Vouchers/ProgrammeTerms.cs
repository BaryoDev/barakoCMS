using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules;
using PhSchool.Rules.Model;
using PhSchool.Rules.Vouchers;

namespace PhSchool.Module.Vouchers;

/// <summary>
/// The rules of a programme as a school enters them, one entry each, so every rule keeps the source it was
/// read in. An entered rule replaces the one the starting table assumes.
/// </summary>
internal static class ProgrammeTerms
{
    private delegate VoucherProgramme Term(VoucherProgramme programme, IReadOnlyList<EntryReader> rows);

    private static readonly Dictionary<string, Term> Terms = new()
    {
        ["first-school-year"] = (p, rows) => p with { FirstSchoolYear = One(rows, r => new SchoolYear(r.RequiredInt("Count"))) },
        ["grades"] = (p, rows) => p with { Grades = One(rows, Grades) },
        ["cut-off"] = (p, rows) => p with { CutOffs = Many(rows, r => new BillingCutOff(r.Int("Instalment"), r.RequiredDate("On"))) },
        ["published-amount"] = (p, rows) => p with { PublishedAmounts = Amounts(rows) },
        ["instalments-per-year"] = (p, rows) => p with { InstalmentsPerYear = One(rows, r => r.RequiredInt("Count")) },
        ["required-document"] = (p, rows) => p with
        {
            RequiredDocuments = Many(rows, r => new RequiredDocument(
                r.RequiredText("Text"), r.RequiredYesNo("Yes"), Source(r), r.Int("FromGrade") is null ? null : r.RequiredGradeLevel("FromGrade"))),
        },
        ["may-not-combine-with"] = (p, rows) => p with { MayNotCombineWith = Many(rows, r => VoucherMapper.ProgrammeId(r.RequiredText("Text"))) },
        ["repeater-may-continue"] = (p, rows) => p with { RepeaterMayContinue = One(rows, YesNo) },
        ["transferee-may-continue"] = (p, rows) => p with { TransfereeMayContinue = One(rows, YesNo) },
        ["lrn-required"] = (p, rows) => p with { LrnRequired = One(rows, YesNo) },
        ["uses-slots"] = (p, rows) => p with { UsesSlots = One(rows, YesNo) },
        ["ceiling"] = (p, rows) => p with { Ceiling = One(rows, r => r.RequiredChoice("Text", Choices.Ceilings)) },
        ["days-to-pay"] = (p, rows) => p with { DaysToPay = One(rows, r => r.RequiredInt("Count")) },
    };

    public static IReadOnlyCollection<string> Names => Terms.Keys;

    public static VoucherProgramme Apply(VoucherProgramme programme, IEnumerable<EntryReader> rows) =>
        rows.GroupBy(r => r.RequiredText("Term")).Aggregate(
            programme,
            (p, term) => Terms.TryGetValue(term.Key, out var apply)
                ? apply(p, [.. term.OrderBy(r => r.EntryId)])
                : throw term.First().Unreadable("Term", "is no rule this version knows"));

    /// <exception cref="EntryValueException">The entry lacks a field its rule needs.</exception>
    public static void Check(EntryReader row) => Apply(new VoucherProgramme("check", "check", new SchoolYear(2027)), [row]);

    private static IReadOnlyList<GradeLevel> Grades(EntryReader row)
    {
        var (from, to) = (row.RequiredGradeLevel("FromGrade").Value, row.RequiredGradeLevel("ToGrade").Value);
        return from <= to
            ? [.. Enumerable.Range(from, to - from + 1).Select(g => new GradeLevel(g))]
            : throw row.Unreadable("ToGrade", "comes before FromGrade");
    }

    private static PolicyValue<IReadOnlyList<PublishedAmount>> Amounts(IReadOnlyList<EntryReader> rows)
    {
        var amounts = rows.SelectMany(r => Grades(r).Select(g => new PublishedAmount(g, r.RequiredPesos("Amount"), r.Text("Text") ?? r.RequiredText("SourceTitle"))));
        return PolicyValue<IReadOnlyList<PublishedAmount>>.Known([.. amounts], WeakestSource(rows), Notes(rows));
    }

    private static bool YesNo(EntryReader row) => row.RequiredYesNo("Yes");

    private static PolicyValue<T> One<T>(IReadOnlyList<EntryReader> rows, Func<EntryReader, T> read) =>
        rows.Count == 1
            ? PolicyValue<T>.Known(read(rows[0]), Source(rows[0]), Notes(rows))
            : throw rows[1].Unreadable("Term", "is entered twice for this programme");

    private static PolicyValue<IReadOnlyList<T>> Many<T>(IReadOnlyList<EntryReader> rows, Func<EntryReader, T> read) =>
        PolicyValue<IReadOnlyList<T>>.Known([.. rows.Select(read)], WeakestSource(rows), Notes(rows));

    /// <summary>A list is only as sure as its least sure row.</summary>
    private static RuleSource WeakestSource(IEnumerable<EntryReader> rows) => rows.Select(Source).MaxBy(s => s.Status switch
    {
        RuleStatus.OfficialText => 0,
        RuleStatus.SchoolPolicy => 1,
        RuleStatus.SecondarySource => 2,
        _ => 3,
    })!;

    private static string Notes(IEnumerable<EntryReader> rows) => string.Join(" ", rows.Select(r => r.Text("Note")).OfType<string>());

    private static RuleSource Source(EntryReader row) => new(
        row.RequiredText("SourceTitle"), row.Text("SourceParagraph"), null, row.RequiredChoice("SourceStatus", Choices.SourceStatuses), row.Text("SourceUrl"));
}
