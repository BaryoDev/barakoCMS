namespace PhSchool.Rules.Vouchers;

internal sealed class DocumentChecks(VoucherIndex index, FindingLog log, GrantChecks grants)
{
    private const int EnoughToBlameTheFiling = 5;

    private sealed record Gap(LearnerCase Learner, VoucherProgramme Programme, RequiredDocument Document);

    public void Missing()
    {
        if (index.Records.Documents is not { } documents)
        {
            return;
        }

        HashSet<(string Learner, string Kind)> once = [.. documents.Select(d => (d.LearnerId, Fold(d.Kind)))];
        HashSet<(string Learner, string Kind)> thisYear = [.. documents.Where(d => d.SchoolYear == index.Year).Select(d => (d.LearnerId, Fold(d.Kind)))];
        List<(LearnerCase Learner, VoucherProgramme Programme)> claims =
        [
            .. grants.Claims()
                .Where(c => !c.Learner.NeverAttended && index.Programmes.TryGetValue(c.Programme, out VoucherProgramme? p) && p.RequiredDocuments.IsKnown)
                .Select(c => (c.Learner, index.Programmes[c.Programme])),
        ];
        List<Gap> gaps =
        [
            .. from claim in claims
               from document in claim.Programme.RequiredDocuments.Value
               where Needs(claim.Learner, document) && !(document.EveryYear ? thisYear : once).Contains((claim.Learner.LearnerId, Fold(document.Kind)))
               select new Gap(claim.Learner, claim.Programme, document),
        ];

        HashSet<Gap> reported = [.. claims.GroupBy(c => c.Programme.Id).SelectMany(p => ReportWholeProgramme([.. p.Select(c => c.Learner)], [.. gaps.Where(g => g.Programme.Id == p.Key)]))];
        foreach (IGrouping<LearnerCase, Gap> learner in gaps.Where(g => !reported.Contains(g)).GroupBy(g => g.Learner))
        {
            ReportLearner(learner.Key, [.. learner]);
        }
    }

    /// <summary>A paper that nobody has was never collected or never encoded. That is one job, not one per learner.</summary>
    private IEnumerable<Gap> ReportWholeProgramme(List<LearnerCase> billed, List<Gap> gaps)
    {
        List<IGrouping<string, Gap>> everyone =
        [
            .. gaps.GroupBy(g => Fold(g.Document.Kind)).Where(g => g.Count() >= EnoughToBlameTheFiling && g.Count() == billed.Count(c => Needs(c, g.First().Document))),
        ];
        if (everyone.Count == 0)
        {
            return [];
        }

        VoucherProgramme programme = gaps[0].Programme;
        List<RequiredDocument> documents = [.. everyone.Select(g => g.First().Document)];
        log.Add(
            VoucherCodes.DocumentsMissing,
            FindingSeverity.Warning,
            [Ref.Programme(programme.Id), .. Ref.Cases(everyone.SelectMany(g => g).Select(g => g.Learner).Distinct())],
            $"No learner billed under {programme.Id} has {Kinds(documents)} on file.",
            $"It is missing for all {everyone.Max(g => g.Count())} who need it.{Doubt(programme, documents)}",
            "Collect it, or enter it if the papers are already in the cabinet.",
            SourceOf(programme, documents));
        return everyone.SelectMany(g => g);
    }

    private void ReportLearner(LearnerCase learner, List<Gap> gaps)
    {
        List<RequiredDocument> documents = [.. gaps.Select(g => g.Document).DistinctBy(d => Fold(d.Kind))];
        VoucherProgramme programme = gaps[0].Programme;
        log.Add(
            VoucherCodes.DocumentsMissing,
            FindingSeverity.Warning,
            Ref.Case(learner),
            $"Learner {learner.LearnerId} is billed with papers missing from the file.",
            $"Not on file: {Kinds(documents)}.{Doubt(programme, documents)}",
            $"Collect it before an auditor asks. A yearly paper must be the one for {index.Year}.",
            SourceOf(programme, documents));
    }

    private static bool Needs(LearnerCase learner, RequiredDocument document) =>
        document.LowestGrade is not { } lowest || learner.Grades.Any(g => g.Value >= lowest.Value);

    private static string Kinds(IEnumerable<RequiredDocument> documents) =>
        string.Join(", ", documents.Select(d => d.Kind).Order(StringComparer.Ordinal));

    private static RuleSource SourceOf(VoucherProgramme programme, IEnumerable<RequiredDocument> documents) =>
        documents.Select(d => d.Source).OfType<RuleSource>().FirstOrDefault() ?? programme.RequiredDocuments.Source;

    private static string Doubt(VoucherProgramme programme, IEnumerable<RequiredDocument> documents)
    {
        List<RequiredDocument> assumed =
        [
            .. documents.Where(d => (d.Source ?? programme.RequiredDocuments.Source).Status == RuleStatus.Assumption),
        ];
        return assumed.Count == 0 ? string.Empty : $" That {Kinds(assumed)} is needed is an assumption that nobody has confirmed.";
    }

    private static string Fold(string kind) => kind.Trim().ToUpperInvariant();
}
