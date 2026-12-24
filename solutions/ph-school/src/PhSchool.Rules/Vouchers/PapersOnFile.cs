using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Which of the papers a programme asks for are in the learner's file.</summary>
internal sealed class PapersOnFile
{
    private readonly SchoolYear _year;
    private readonly ILookup<(string Learner, string Kind), DocumentOnFile> _held;
    private readonly HashSet<(string Learner, string Kind)> _waived;

    public PapersOnFile(VoucherIndex index)
    {
        _year = index.Year;
        IReadOnlyList<DocumentOnFile> documents = index.Records.Documents ?? [];
        _held = documents.Where(d => !d.IsWaived).ToLookup(d => (d.LearnerId, Fold(d.Kind)));
        _waived = [.. documents.Where(d => d.IsWaived).Select(d => (d.LearnerId, Fold(d.Kind)))];
        IsKept = index.Records.Documents is not null;
    }

    /// <summary>False when no list of papers was given, so nothing can be said about one that is missing.</summary>
    public bool IsKept { get; }

    public IEnumerable<DocumentOnFile> Copies(string learner, RequiredDocument document) =>
        _held[(learner, Fold(document.Kind))].Where(d => !document.EveryYear || d.SchoolYear == _year);

    public bool Has(string learner, RequiredDocument document) => Copies(learner, document).Any();

    public bool IsWaived(string learner, RequiredDocument document) => _waived.Contains((learner, Fold(document.Kind)));

    public static bool Needs(IEnumerable<GradeLevel> grades, RequiredDocument document) =>
        document.LowestGrade is not { } lowest || grades.Any(g => g.Value >= lowest.Value);

    public static string Fold(string kind) => kind.Trim().ToUpperInvariant();

    public static string Names(IEnumerable<RequiredDocument> documents) => Text.Ids(documents.Select(d => Text.Paper(d.Kind)));

    public static string Doubt(VoucherProgramme programme, IEnumerable<RequiredDocument> documents)
    {
        List<RequiredDocument> assumed = [.. documents.Where(d => (d.Source ?? programme.RequiredDocuments.Source).Status == RuleStatus.Assumption)];
        return assumed.Count == 0 ? string.Empty : $" That {Names(assumed)} {Text.Verb(assumed.Select(d => Fold(d.Kind)).Distinct().Count())} needed is an assumption that nobody has confirmed.";
    }
}
