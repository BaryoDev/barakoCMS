using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>What only shows when the whole list is looked at: who is missing, too many, or added up wrong.</summary>
internal sealed class CoverageChecks(VoucherIndex index, FindingLog log, ContinuingChecks continuing, AttendanceView attendance)
{
    private readonly ILookup<string, VoucherBillingLine> _byProgramme = index.LiveLines.ToLookup(l => l.ProgrammeId, StringComparer.Ordinal);
    private readonly ILookup<(string Learner, string Programme), string> _cancelled = index.Records.BillingLines
        .Where(l => l.Status == BillingLineStatus.Cancelled && l.SchoolYear == index.Year)
        .ToLookup(l => (l.LearnerId, l.ProgrammeId), l => l.Id);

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
                log.Add(
                    VoucherCodes.NoBillingYet,
                    FindingSeverity.Info,
                    [Ref.Programme(programme.Key)],
                    $"Nothing has been billed under {programme.Key} for {index.Year}.",
                    $"There {Text.Verb(programme.Count())} {Text.Count(programme.Count(), "active grant")}.",
                    "Learners left off the bill are looked for once there is a bill.");
                continue;
            }

            List<VoucherGrant> missing = [.. programme.Where(g => !index.IsBilled(g.LearnerId, g.ProgrammeId) && ShouldBeBilled(g))];
            ReportNotBilled(programme.Key, missing, lines);
        }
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

    private void AddNotBilled(string programme, List<VoucherGrant> grants, string problem)
    {
        List<string> cancelled = [.. grants.SelectMany(g => _cancelled[(g.LearnerId, programme)])];
        Centavos amount = grants.Aggregate(Centavos.Zero, (sum, g) => sum + g.Amount);
        log.Add(
            VoucherCodes.NotBilled,
            FindingSeverity.Warning,
            grants.SelectMany(g => new[] { Ref.Grant(g), Ref.Learner(g.LearnerId) }),
            problem,
            $"{Text.Named("Grant", grants.Select(g => g.Id))} {Text.Verb(grants.Count, "comes", "come")} to PHP {amount}, and {Text.Verb(grants.Count, "the learner is", "the learners are")} enrolled."
            + (cancelled.Count == 0 ? string.Empty : $" {Text.Named("Line", cancelled)} {Text.Verb(cancelled.Count, "was", "were")} cancelled and not replaced."),
            $"Look why {Text.Verb(grants.Count, "the learner was", "they were")} left off. Add {Text.Verb(grants.Count, "the learner", "them")} to the billing, or end the grant if {Text.Verb(grants.Count, "the learner", "they")} may not be billed.");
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

    private static bool WasHere(IReadOnlyList<Enrolment> enrolments, VoucherProgramme? programme)
    {
        List<Enrolment> dated = [.. enrolments.Where(e => !VoucherIndex.HasNoKnownEnd(e))];
        return programme?.CutOffs is { IsKnown: true } cutOffs && cutOffs.Value.Count > 0
            ? dated.Any(e => cutOffs.Value.Any(c => VoucherIndex.Covers(e, c.On)))
            : dated.Any(e => !VoucherIndex.HasLeft(e));
    }

    private bool WasAbsent(string learnerId)
    {
        int limit = index.Records.Settings.AbsentDaysThatCount.Value;
        return attendance.DaysWithoutEverAttending(learnerId) >= limit
            || attendance.DaysSinceLastPresent(learnerId, DateOnly.MaxValue) >= limit
            || (attendance.HasAnyRow && !attendance.HasRows(learnerId) && attendance.SectionHasRows(learnerId));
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
