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

    private sealed record Late(LearnerCase Learner, string BillingId, DateOnly Complete, RequiredDocument Document, DateOnly CameOn);

    /// <summary>
    /// When the papers came in, as far as somebody wrote it down. A paper with no day is not judged, and neither is
    /// one that another copy already stands in for.
    /// </summary>
    public void WhenTheyCame()
    {
        ILookup<string, DocumentOnFile> held = (index.Records.Documents ?? []).ToLookup(d => d.LearnerId, StringComparer.Ordinal);
        ReportDaysToCome(held);
        Dictionary<string, DateOnly> completeOn = (index.Records.Receivables ?? [])
            .Where(b => b.DocumentsCompleteOn is not null)
            .GroupBy(b => b.BillingId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().DocumentsCompleteOn!.Value, StringComparer.Ordinal);
        List<Late> afterTheBill = [];
        List<(LearnerCase Learner, VoucherProgramme Programme, RequiredDocument Document, DateOnly CameOn)> afterTheCutOff = [];
        foreach ((LearnerCase learner, string id) in grants.Claims().Where(c => !c.Learner.NeverAttended))
        {
            if (!index.Programmes.TryGetValue(id, out VoucherProgramme? programme) || !programme.RequiredDocuments.IsKnown)
            {
                continue;
            }

            IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(id);
            VoucherBillingLine? first = lines.Where(l => completeOn.ContainsKey(l.BillingId)).MinBy(l => completeOn[l.BillingId]);
            foreach (RequiredDocument document in programme.RequiredDocuments.Value.Where(d => Needs(learner, d)))
            {
                if (CameOn(held[learner.LearnerId], document) is not { } came)
                {
                    continue;
                }

                if (first is not null && came > completeOn[first.BillingId])
                {
                    afterTheBill.Add(new Late(learner, first.BillingId, completeOn[first.BillingId], document, came));
                }
                else if (came > lines.Min(index.CutOffFor))
                {
                    afterTheCutOff.Add((learner, programme, document, came));
                }
            }
        }

        foreach (IGrouping<string, Late> bill in afterTheBill.GroupBy(l => l.BillingId, StringComparer.Ordinal))
        {
            ReportAfterTheBill([.. bill]);
        }

        foreach (var programme in afterTheCutOff.GroupBy(l => l.Programme.Id, StringComparer.Ordinal))
        {
            log.Add(
                VoucherCodes.PaperAfterCutOff,
                FindingSeverity.Info,
                Ref.Cases(programme.Select(l => l.Learner).Distinct()),
                $"{programme.Select(l => l.Learner).Distinct().Count()} learner(s) billed under {programme.Key} have a paper that came in after the billing cut-off.",
                $"{Some(programme.Select(l => (l.Learner, l.Document, l.CameOn)))} No official text that was read here says whether a paper may come after the cut-off.",
                "Ask the programme office if you are not sure.");
        }
    }

    /// <summary>The day the first copy came, or null when no copy is held or one of them has no day that can be true.</summary>
    private DateOnly? CameOn(IEnumerable<DocumentOnFile> held, RequiredDocument document)
    {
        List<DocumentOnFile> copies = [.. held.Where(d => Fold(d.Kind) == Fold(document.Kind) && (!document.EveryYear || d.SchoolYear == index.Year))];
        return copies.Count == 0 || copies.Any(d => d.ReceivedOn is null || d.ReceivedOn > index.Records.AsOf) ? null : copies.Min(d => d.ReceivedOn);
    }

    private void ReportAfterTheBill(List<Late> late)
    {
        List<LearnerCase> learners = [.. late.Select(l => l.Learner).Distinct()];
        VoucherProgramme programme = index.Programmes[learners[0].Lines.First(l => l.BillingId == late[0].BillingId).ProgrammeId];
        log.Add(
            VoucherCodes.PaperAfterBill,
            FindingSeverity.Warning,
            [Ref.Billing(late[0].BillingId), .. Ref.Cases(learners)],
            $"Bill {late[0].BillingId} says its papers were complete, and papers of {learners.Count} learner(s) came in later.",
            $"The bill says {Text.Day(late[0].Complete)}. {Some(late.Select(l => (l.Learner, l.Document, l.CameOn)))}{Doubt(programme, late.Select(l => l.Document))}",
            "Correct the day the paper came in, or the day on the bill. The government's time to pay runs from complete papers.");
    }

    private void ReportDaysToCome(ILookup<string, DocumentOnFile> held)
    {
        if (index.Records.AsOf is not { } today)
        {
            return;
        }

        foreach (LearnerCase learner in index.OpenCases)
        {
            List<DocumentOnFile> toCome = [.. held[learner.LearnerId].Where(d => d.ReceivedOn > today).OrderBy(d => d.Kind, StringComparer.Ordinal).ThenBy(d => d.ReceivedOn)];
            if (toCome.Count > 0)
            {
                log.Add(
                    VoucherCodes.DateNotPossible,
                    FindingSeverity.Warning,
                    Ref.Case(learner),
                    $"A paper of learner {learner.LearnerId} is dated after the day of this check.",
                    $"{string.Join(", ", toCome.Select(d => $"{d.Kind} on {Text.Day(d.ReceivedOn!.Value)}"))}, and today is {Text.Day(today)}.",
                    "Look at the paper and correct the day it came in. If it has not come in, do not mark it received.");
            }
        }
    }

    private static string Some(IEnumerable<(LearnerCase Learner, RequiredDocument Document, DateOnly CameOn)> papers)
    {
        List<string> all = [.. papers.OrderBy(p => p.Learner.LearnerId, StringComparer.Ordinal).ThenBy(p => p.Document.Kind, StringComparer.Ordinal).Select(p => $"{p.Learner.LearnerId}: {p.Document.Kind} on {Text.Day(p.CameOn)}")];
        return string.Join(", ", all.Take(EnoughToBlameTheFiling)) + (all.Count > EnoughToBlameTheFiling ? $" and {all.Count - EnoughToBlameTheFiling} more." : ".");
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
