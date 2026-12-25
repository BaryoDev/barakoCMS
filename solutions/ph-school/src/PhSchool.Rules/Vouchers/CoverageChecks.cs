using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>What only shows when the whole list is looked at: who is missing, too many, or added up wrong.</summary>
internal sealed class CoverageChecks(VoucherIndex index, FindingLog log, GrantChecks grants, ContinuingChecks continuing, AttendanceView attendance, Receipts receipts)
{
    private const int EnoughToBlameTheBill = 5;

    private readonly PapersOnFile _papers = new(index);
    private readonly ILookup<string, VoucherBillingLine> _byProgramme = index.LiveLines.ToLookup(l => l.ProgrammeId, StringComparer.Ordinal);
    private readonly ILookup<(string Learner, string Programme), string> _cancelled = index.Records.BillingLines
        .Where(l => l.Status == BillingLineStatus.Cancelled && l.SchoolYear == index.Year)
        .ToLookup(l => (l.LearnerId, l.ProgrammeId), l => l.Id);

    private Birthdays? _birthdays;

    public void GranteesNotBilled()
    {
        foreach (IGrouping<string, VoucherGrant> programme in index.Grants
            .Where(g => g.Status == GrantStatus.Active)
            .DistinctBy(g => (g.LearnerId, g.ProgrammeId))
            .GroupBy(g => g.ProgrammeId, StringComparer.Ordinal))
        {
            List<VoucherBillingLine> lines = [.. _byProgramme[programme.Key]];
            if (lines.Count == 0)
            {
                ReportNothingBilled(programme.Key, [.. programme]);
                continue;
            }

            List<VoucherGrant> missing = [.. programme.Where(g => !index.IsBilled(g.LearnerId, g.ProgrammeId) && ShouldBeBilled(g))];
            Dictionary<string, List<RequiredDocument>> waiting = missing.ToDictionary(g => g.Id, WaitsFor);
            ReportWaiting(programme.Key, [.. missing.Where(g => waiting[g.Id].Count > 0)], waiting);
            ReportNotBilled(programme.Key, [.. missing.Where(g => waiting[g.Id].Count == 0)], lines);
        }
    }

    private void ReportNothingBilled(string id, List<VoucherGrant> granted)
    {
        string problem = $"Nothing has been billed under {id} for {index.Year}.";
        List<VoucherGrant> owed = [.. granted.Where(ShouldBeBilled)];
        VoucherProgramme? programme = index.Programmes.GetValueOrDefault(id);
        bool isKnown = programme?.CutOffs is { IsKnown: true, Value.Count: > 0 };
        if (owed.Count == 0 || (!isKnown && !(index.Records.AsOf > index.Records.YearEndsOn)) || (isKnown && !programme!.CutOffs.Value.Any(c => IsLongPast(c.On))))
        {
            log.Add(
                VoucherCodes.NoBillingYet,
                FindingSeverity.Info,
                [Ref.Programme(id)],
                problem,
                $"There {Text.Verb(granted.Count)} {Text.Count(granted.Count, "active grant")}.",
                "Learners left off the bill are looked for once there is a bill.");
            return;
        }

        Centavos amount = Total(owed.Select(g => g.Amount));
        string late = isKnown ? $"The first cut-off was {Text.Day(programme!.CutOffs.Value.Min(c => c.On))}.{GivenDays}" : $"The school year ended on {Text.Day(index.Records.YearEndsOn!.Value)}.";
        log.Add(
            VoucherCodes.ProgrammeNotBilled,
            FindingSeverity.Warning,
            [Ref.Programme(id), .. owed.Select(Ref.Grant), .. owed.Select(g => Ref.Learner(g.LearnerId))],
            problem,
            $"There {Text.Verb(owed.Count)} {Text.Count(owed.Count, "active grant")} of learners who were here, PHP {amount} in all. {late}",
            "Look whether it was billed on paper, and enter that bill. If it was not, bill it, or ask the programme office whether it may still be billed.");
    }

    private string GivenDays =>
        $" The {index.Records.Settings.DaysToBill.Value} days that the check gives a school to make a bill are an assumption that nobody has confirmed.";

    private bool HasPassed(DateOnly cutOff) => index.Records.AsOf is not { } today || cutOff < today;

    private bool IsLongPast(DateOnly cutOff) => index.Records.AsOf is not { } today || cutOff.AddDays(index.Records.Settings.DaysToBill.Value) < today;

    /// <summary>The bill of this cut-off should be there: others of the grade are on it, or the days to make it are over.</summary>
    private bool IsDue(string programme, DateOnly cutOff, IEnumerable<GradeLevel> grades) =>
        HasPassed(cutOff) && (IsLongPast(cutOff) || _byProgramme[programme].Any(l => grades.Contains(l.GradeLevel) && index.CutOffFor(l) == cutOff));

    /// <summary>
    /// Papers the learner still has to bring. One that no billed learner has on file was never entered, so it explains
    /// nothing, and one that was waived is not coming.
    /// </summary>
    private List<RequiredDocument> WaitsFor(VoucherGrant grant)
    {
        if (!_papers.IsKept || index.Programmes.GetValueOrDefault(grant.ProgrammeId)?.RequiredDocuments is not { IsKnown: true } required)
        {
            return [];
        }

        List<GradeLevel> grades = [.. index.EnrolmentsOf(grant.LearnerId).Select(e => e.GradeLevel)];
        return
        [
            .. required.Value.Where(d =>
                PapersOnFile.Needs(grades, d)
                && !_papers.Has(grant.LearnerId, d)
                && !_papers.IsWaived(grant.LearnerId, d)
                && _byProgramme[grant.ProgrammeId].Any(l => _papers.Has(l.LearnerId, d))),
        ];
    }

    private void ReportWaiting(string programme, List<VoucherGrant> waiting, Dictionary<string, List<RequiredDocument>> papers)
    {
        if (waiting.Count == 0)
        {
            return;
        }

        List<string> each = [.. waiting.OrderBy(g => g.LearnerId, StringComparer.Ordinal).Select(g => $"{g.LearnerId}: {PapersOnFile.Names(papers[g.Id])}")];
        log.Add(
            VoucherCodes.WaitingForPaper,
            FindingSeverity.Info,
            waiting.SelectMany(g => new[] { Ref.Grant(g), Ref.Learner(g.LearnerId) }).Append(Ref.Programme(programme)),
            $"{Text.Count(waiting.Count, "learner")} with a grant under {programme} {Text.Verb(waiting.Count)} not billed and {Text.Verb(waiting.Count, "has", "have")} a paper missing.",
            $"Not on file yet: {Text.List(each)}.{(index.Programmes.TryGetValue(programme, out VoucherProgramme? rules) ? PapersOnFile.Doubt(rules, waiting.SelectMany(g => papers[g.Id]).DistinctBy(d => d.Kind)) : string.Empty)}",
            "Bill the learner when the paper comes.");
    }

    /// <summary>An instalment with a cut-off of its own that has passed, and that is on no bill.</summary>
    public void InstalmentsNotBilled()
    {
        foreach (string id in _byProgramme.Select(p => p.Key).Order(StringComparer.Ordinal))
        {
            if (index.Records.AsOf is null || !index.Programmes.TryGetValue(id, out VoucherProgramme? programme) || !programme.CutOffs.IsKnown)
            {
                continue;
            }

            int most = programme.InstalmentsPerYear.IsKnown ? programme.InstalmentsPerYear.Value : int.MaxValue;
            foreach (BillingCutOff cutOff in programme.CutOffs.Value.Where(c => c.Instalment >= 1 && c.Instalment <= most && HasPassed(c.On)).OrderBy(c => c.Instalment))
            {
                CheckInstalment(programme, cutOff);
            }
        }
    }

    private void CheckInstalment(VoucherProgramme programme, BillingCutOff cutOff)
    {
        HashSet<string> billed =
        [
            .. index.LiveLines.Concat(index.AllLiveLines)
                .Where(l => l.ProgrammeId == programme.Id && (l.Instalment is null || l.Instalment == cutOff.Instalment))
                .Select(l => l.LearnerId),
        ];
        HashSet<GradeLevel> billedIn = [.. index.LiveLines.Where(l => l.ProgrammeId == programme.Id && l.Instalment == cutOff.Instalment).Select(l => l.GradeLevel)];
        List<LearnerCase> without = [.. grants.Claims().Where(c => c.Programme == programme.Id && !billed.Contains(c.Learner.LearnerId) && IsOwed(c.Learner, programme.Id, cutOff.On) && (IsLongPast(cutOff.On) || billedIn.Overlaps(c.Learner.Grades))).Select(c => c.Learner)];
        foreach (LearnerCase learner in without)
        {
            index.Corrected.AddMissing(programme.Id, learner.Grades[0], index.GrantFor(learner, programme.Id)!.Amount);
        }

        if (without.Count >= EnoughToBlameTheBill || (without.Count > 0 && billed.Count == 0))
        {
            AddInstalment(
                programme,
                without,
                billed.Count == 0
                    ? $"Instalment {cutOff.Instalment} of {programme.Id} was never billed, and its cut-off has passed."
                    : $"{without.Count} learners billed under {programme.Id} are not on the bill of instalment {cutOff.Instalment}.",
                $"The cut-off was {Text.Day(cutOff.On)}. {Text.Count(without.Count, "learner")} with a grant {Text.Verb(without.Count, "was", "were")} enrolled that day and {Text.Verb(without.Count, "is", "are")} billed for another instalment only.{(billed.Count == 0 ? GivenDays : string.Empty)}");
            return;
        }

        foreach (LearnerCase learner in without)
        {
            AddInstalment(
                programme,
                [learner],
                $"Learner {learner.LearnerId} is billed under {programme.Id}, and not for instalment {cutOff.Instalment}.",
                $"The cut-off was {Text.Day(cutOff.On)}, and the learner was enrolled that day. The claim is on {Text.Lines(learner.LinesOf(programme.Id))} only.");
        }
    }

    private void AddInstalment(VoucherProgramme programme, List<LearnerCase> learners, string problem, string evidence) =>
        log.AddByRule(
            VoucherCodes.InstalmentNotBilled,
            programme.CutOffs,
            "billing cut-off",
            [Ref.Programme(programme.Id), .. learners.SelectMany(c => Ref.Lines(c.LinesOf(programme.Id)).Append(Ref.Learner(c.LearnerId)))],
            problem,
            evidence,
            "Look whether it was billed under another number or on paper only. If not, bill it, or ask the programme office whether it may still be billed.",
            FindingSeverity.Warning);

    private bool IsOwed(LearnerCase learner, string programme, DateOnly cutOff)
    {
        VoucherGrant grant = index.GrantFor(learner, programme)!;
        return learner is { StandingReported: false, BilledTwice: false, AmountReported: false, TwoProgrammesReported: false, CountedElsewhere: false }
            && !receipts.IsReported(learner.LearnerId, programme)
            && learner.Enrolments.Any(e => !VoucherIndex.HasNoKnownEnd(e) && VoucherIndex.Covers(e, cutOff))
            && (grant.Status == GrantStatus.Active || grant.EndedOn >= cutOff)
            && learner.LinesOf(programme).Sum(l => l.Amount.Value) < grant.Amount.Value
            && !continuing.MayNotBeBilledHere(learner.LearnerId, programme);
    }

    private void ReportNotBilled(string programme, List<VoucherGrant> missing, List<VoucherBillingLine> lines)
    {
        foreach (IGrouping<GradeLevel, VoucherGrant> grade in missing.GroupBy(g => index.EnrolmentsOf(g.LearnerId)[0].GradeLevel))
        {
            foreach (VoucherGrant grant in grade)
            {
                index.Corrected.AddMissing(programme, grade.Key, grant.Amount);
            }

            if (lines.All(l => l.GradeLevel != grade.Key))
            {
                AddNotBilled(programme, [.. grade], $"No learner in {grade.Key} is billed under {programme}, and {grade.Count()} have an active grant.");
                continue;
            }

            foreach (VoucherGrant grant in grade)
            {
                AddNotBilled(programme, [grant], $"Learner {grant.LearnerId} has an active grant and is not billed under {programme}.");
            }
        }
    }

    /// <summary>Billed learners who may be the child of this grant under another record.</summary>
    private IEnumerable<string> BilledAlike(string learner) =>
        index.BilledLookAlikes(learner).Where(c => !c.Blocked)
            .Concat(Birthdays.Near(index.People[learner].BirthDate).Where(c =>
                !index.AreTwoChildren(c.LearnerId, learner) && index.People[c.LearnerId].AlmostLike(index.People[learner]) is { IsStrong: true }))
            .Select(c => c.LearnerId)
            .Where(id => id != learner)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

    private Birthdays Birthdays => _birthdays ??= new Birthdays(index);

    private void AddNotBilled(string programme, List<VoucherGrant> grants, string problem)
    {
        List<(string Learner, string Billed)> alike = [.. grants.SelectMany(g => BilledAlike(g.LearnerId).Select(id => (g.LearnerId, id)))];
        List<string> cancelled = [.. grants.SelectMany(g => _cancelled[(g.LearnerId, programme)])];
        Centavos amount = grants.Aggregate(Centavos.Zero, (sum, g) => sum + g.Amount);
        log.Add(
            VoucherCodes.NotBilled,
            FindingSeverity.Warning,
            grants.SelectMany(g => new[] { Ref.Grant(g), Ref.Learner(g.LearnerId) }).Concat(alike.Select(a => Ref.Learner(a.Billed))),
            problem,
            $"{Text.Named("Grant", grants.Select(g => g.Id))} {Text.Verb(grants.Count, "comes", "come")} to PHP {amount}, and {Text.Verb(grants.Count, "the learner is", "the learners are")} enrolled."
            + (cancelled.Count == 0 ? string.Empty : $" {Text.Named("Line", cancelled)} {Text.Verb(cancelled.Count, "was", "were")} cancelled and not replaced.")
            + (alike.Count == 0 ? string.Empty : $" Learners {Text.List([.. alike.Select(a => $"{a.Learner} and {a.Billed}")])} may be one child on two records, and the second one is already billed."),
            alike.Count > 0
                ? "Compare the birth certificates of the two records first. If it is one child, keep one record, end the other grant, and do not bill the child again. If they are two children, write on the learner record who checked it and when, and then add the learner to the billing."
                : $"Look why {Text.Verb(grants.Count, "the learner was", "they were")} left off. Add {Text.Verb(grants.Count, "the learner", "them")} to the billing, or end the grant if {Text.Verb(grants.Count, "the learner", "they")} may not be billed.");
    }

    private bool ShouldBeBilled(VoucherGrant grant)
    {
        IReadOnlyList<Enrolment> enrolments = index.EnrolmentsOf(grant.LearnerId);
        if (index.ExplainedGrants.Contains(grant.Id) || enrolments.Count == 0 || !index.Learners.ContainsKey(grant.LearnerId))
        {
            return false;
        }

        VoucherProgramme? programme = index.Programmes.GetValueOrDefault(grant.ProgrammeId);
        return WasHere(enrolments, programme)
            && !WasAbsent(grant.LearnerId)
            && !IsBilledElsewhere(grant)
            && !continuing.MayNotBeBilledHere(grant.LearnerId, grant.ProgrammeId)
            && (programme is null || Covers(programme, enrolments));
    }

    private bool WasHere(IReadOnlyList<Enrolment> enrolments, VoucherProgramme? programme)
    {
        List<Enrolment> dated = [.. enrolments.Where(e => !VoucherIndex.HasNoKnownEnd(e))];
        return programme?.CutOffs is { IsKnown: true } cutOffs && cutOffs.Value.Count > 0
            ? dated.Any(e => cutOffs.Value.Any(c => VoucherIndex.Covers(e, c.On) && IsDue(programme.Id, c.On, enrolments.Select(x => x.GradeLevel))))
            : dated.Any(e => !VoucherIndex.HasLeft(e));
    }

    private bool WasAbsent(string learnerId)
    {
        int limit = index.Records.Settings.AbsentDaysThatCount.Value;
        return attendance.DaysWithoutEverAttending(learnerId) >= limit
            || attendance.DaysSinceLastPresent(learnerId, DateOnly.MaxValue) >= limit
            || (attendance.HasAnyRow && !attendance.HasRows(learnerId) && attendance.SectionHasRowsWhileHere(learnerId));
    }

    private static bool Covers(VoucherProgramme programme, IReadOnlyList<Enrolment> enrolments) =>
        !programme.Grades.IsKnown || enrolments.Any(e => programme.Grades.Value.Contains(e.GradeLevel));

    private bool IsBilledElsewhere(VoucherGrant grant) =>
        index.ProgrammesBilledFor(grant.LearnerId).Any(p => index.Excluding(p, grant.ProgrammeId) is not null);

    public void Slots()
    {
        if (index.Records.Slots is not { } slots)
        {
            return;
        }

        foreach (string programme in index.LiveLines.Select(l => l.ProgrammeId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            List<SlotAllotment> own = [.. slots.Where(s => s.SchoolYear == index.Year && s.ProgrammeId == programme)];
            if (own.Count > 0)
            {
                CompareSlots(programme, own);
                continue;
            }

            if (index.Programmes.GetValueOrDefault(programme)?.UsesSlots is { IsKnown: true, Value: true })
            {
                log.Add(
                    VoucherCodes.InputMissing,
                    FindingSeverity.Info,
                    [Ref.Programme(programme)],
                    $"The number of slots given under {programme} for {index.Year} has not been entered.",
                    "Whether there are more grantees than slots cannot be checked.",
                    "Enter it from the allotment notice.");
            }
        }
    }

    private void CompareSlots(string programme, List<SlotAllotment> slots)
    {
        List<(string Learner, GradeLevel Grade, bool Stays)> billed =
        [
            .. index.OpenCases
                .Where(c => c.GrantedProgrammeIds.Contains(programme) && c is { GradeReported: false, TwoProgrammesReported: false, CountedElsewhere: false })
                .Select(c => (c.LearnerId, c.Grades[0], c.Enrolments.Any(e => !VoucherIndex.HasLeft(e)))),
        ];
        HashSet<string> setAside = [.. index.Cases.Where(c => c.Blocked || c.GradeReported || c.TwoProgrammesReported || c.CountedElsewhere).Select(c => c.LearnerId)];
        List<(string Learner, GradeLevel Grade)> granted =
        [
            .. index.Grants
                .Where(g => g.ProgrammeId == programme && g.Status == GrantStatus.Active && !setAside.Contains(g.LearnerId) && !index.ExplainedGrants.Contains(g.Id))
                .Select(g => g.LearnerId)
                .Distinct(StringComparer.Ordinal)
                .Select(id => (Learner: id, Staying: index.EnrolmentsOf(id).FirstOrDefault(e => !VoucherIndex.HasLeft(e))))
                .Where(x => x.Staying is not null)
                .Select(x => (x.Learner, x.Staying!.GradeLevel)),
        ];

        List<string> over = [];
        HashSet<string> learners = new(StringComparer.Ordinal);
        bool billedOver = false;
        foreach (IGrouping<GradeLevel?, SlotAllotment> part in slots.GroupBy(s => s.GradeLevel))
        {
            int allotted = part.Sum(s => s.Slots);
            List<string> lines = [.. billed.Where(b => part.Key is null || b.Grade == part.Key).Select(b => b.Learner)];
            List<string> holders = [.. granted.Where(g => part.Key is null || g.Grade == part.Key).Select(g => g.Learner)];
            if (lines.Count <= allotted && holders.Count <= allotted)
            {
                continue;
            }

            over.Add($"{part.Key?.ToString() ?? "All grades"} has {Text.Count(allotted, "slot")}, {Text.Count(holders.Count, "grantee")} now enrolled and {lines.Count} billed");
            learners.UnionWith(lines.Count > allotted ? lines : holders);
            billedOver |= billed.Count(b => b.Stays && (part.Key is null || b.Grade == part.Key)) > allotted;
        }

        if (over.Count > 0)
        {
            ReportOverSlots(programme, over, learners, billedOver);
        }
    }

    private void ReportOverSlots(string programme, List<string> over, IEnumerable<string> learners, bool billedOver) =>
        log.Add(
            VoucherCodes.OverSlots,
            billedOver ? FindingSeverity.Error : FindingSeverity.Warning,
            learners.Select(Ref.Learner).Append(Ref.Programme(programme)),
            $"There are more grantees under {programme} than the slots given to the school.",
            string.Join(". ", over.Order(StringComparer.Ordinal)) + ".",
            "Compare the grantee list with the allotment notice. The learners over the number may not be paid for.");

    public void Summary()
    {
        if (index.Records.BillingSummary is not { } summary)
        {
            return;
        }

        ILookup<(string, string), VoucherBillingLine> lineOf = index.LiveLines.ToLookup(l => (l.BillingId, l.ProgrammeId));
        ILookup<(string, string), BillingSummaryLine> rowOf = summary.ToLookup(s => (s.BillingId, s.ProgrammeId));
        HashSet<(string Billing, string Programme)> bills =
        [
            .. index.LiveLines.Select(l => (l.BillingId, l.ProgrammeId)),
            .. summary.Select(s => (s.BillingId, s.ProgrammeId)),
        ];
        foreach ((string billing, string programme) in bills.Where(b => !index.BillYears.IsForAnotherYear(b.Billing)).OrderBy(b => b.Billing, StringComparer.Ordinal).ThenBy(b => b.Programme, StringComparer.Ordinal))
        {
            List<VoucherBillingLine> lines = [.. lineOf[(billing, programme)]];
            List<BillingSummaryLine> rows = [.. rowOf[(billing, programme)]];
            if (rows.Count > 0)
            {
                CompareSummary(billing, programme, lines, rows);
            }
            else
            {
                bool isDraft = lines.All(l => l.Status == BillingLineStatus.Draft);
                log.Add(
                    VoucherCodes.NoSummary,
                    FindingSeverity.Info,
                    [Ref.Billing(billing)],
                    $"Bill {billing} has no summary by grade for {programme}.",
                    "The lines cannot be compared with what was reported.",
                    isDraft ? "Make the summary from the lines before the bill goes out." : "Enter the summary that went with the billing.");
            }
        }
    }

    private void CompareSummary(string billing, string programme, List<VoucherBillingLine> lines, List<BillingSummaryLine> rows)
    {
        bool isOnlyBill = _byProgramme[programme].All(l => l.BillingId == billing);
        List<string> different = [];
        foreach (GradeLevel grade in lines.Select(l => l.GradeLevel).Concat(rows.Select(r => r.GradeLevel)).Distinct().OrderBy(g => g.Value))
        {
            int learners = rows.Where(r => r.GradeLevel == grade).Sum(r => r.Learners);
            Centavos total = Total(rows.Where(r => r.GradeLevel == grade).Select(r => r.Total));
            List<Centavos> billed = [.. lines.Where(l => l.GradeLevel == grade).Select(l => l.Amount)];
            if (!index.Corrected.CanGive(billing, programme, lines, grade, learners, total.Value, isOnlyBill))
            {
                different.Add($"{grade}: the summary says {Text.Count(learners, "learner")} and PHP {total}, the lines say {billed.Count} and PHP {Total(billed)}");
            }
        }

        if (different.Count > 0)
        {
            log.Add(
                VoucherCodes.SummaryDiffers,
                FindingSeverity.Error,
                [Ref.Billing(billing), Ref.Programme(programme)],
                $"The summary of bill {billing} does not add up to its lines.",
                string.Join(". ", different) + ".",
                "Make the summary again from the lines, and find the line that was added or removed after it was made.");
        }
    }

    private static Centavos Total(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, amount) => sum + amount);
}
