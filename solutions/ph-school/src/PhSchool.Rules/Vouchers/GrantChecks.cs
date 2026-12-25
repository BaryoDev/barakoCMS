using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the learner has the grant that is billed, and may use it in this grade and this school.</summary>
internal sealed class GrantChecks(VoucherIndex index, FindingLog log, GrantFinder finder, Receipts receipts)
{
    private readonly ILookup<(string Programme, string Certificate), VoucherGrant> _unbilledByCertificate = index.Grants
        .Where(g => g.Status == GrantStatus.Active && Number.Normal(g.CertificateNumber) is not null && !index.IsBilled(g.LearnerId, g.ProgrammeId))
        .ToLookup(g => (g.ProgrammeId, Number.Normal(g.CertificateNumber)!));

    public void BeforeTheProgrammeBegan()
    {
        foreach (IGrouping<string, VoucherBillingLine> early in index.AllLiveLines
            .Where(l => index.BeganLater(l) && !IsAlreadyRefused(l))
            .GroupBy(l => l.ProgrammeId, StringComparer.Ordinal))
        {
            PolicyValue<SchoolYear> start = index.StartOf(early.Key)!;
            index.Corrected.Drop(early);
            log.AddByRule(
                VoucherCodes.BeforeProgrammeBegan,
                start,
                "first school year of the programme",
                [.. Ref.Lines(early), Ref.Programme(early.Key)],
                $"Programme {early.Key} is billed for a school year before it began.",
                $"It starts in {start.Value}. {Text.LinesFirst(early)} {Text.Verb(early.Count())} for {string.Join(" and ", early.Select(l => l.SchoolYear).Distinct().OrderBy(y => y.StartYear))}.",
                "Check the school year on the lines and correct it if it is wrong. If it is right, take the lines off the billing.");
        }
    }

    public void DatedAnotherYear()
    {
        foreach (var lines in index.BillYears.Misdated
            .Where(l => !index.BeganLater(l) && !IsAlreadyRefused(l))
            .GroupBy(l => l.SchoolYear))
        {
            bool isToCome = lines.Key.StartYear > index.Year.StartYear;
            index.Corrected.Drop(lines);
            index.Corrected.AlsoOnBill(lines.Where(l => l.SchoolYear != index.Year && !index.BillYears.IsAdopted(l.Id)));
            log.Add(
                VoucherCodes.SchoolYearDiffers,
                isToCome ? FindingSeverity.Error : FindingSeverity.Warning,
                [.. Ref.Lines(lines), .. lines.Select(l => Ref.Billing(l.BillingId)), .. lines.Select(l => Ref.Learner(l.LearnerId))],
                $"{Text.Count(lines.Count(), "billing line")} {Text.Verb(lines.Count())} dated {lines.Key}, which does not fit the billing.",
                $"{Text.LinesFirst(lines)}, on {Text.Named("bill", lines.Select(l => l.BillingId))}. "
                + (isToCome ? $"That year comes after {index.Year}." : "Most lines of the billing are for another school year."),
                "Correct the school year on the line, or move the line to the billing of its own year.");
        }
    }

    private bool IsAlreadyRefused(VoucherBillingLine line) =>
        index.BillYears.IsAdopted(line.Id) && index.CaseOf(line.LearnerId) is { Blocked: true };

    public void WithoutGrant()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            foreach (string programme in learner.ProgrammeIds.Where(p => index.GrantFor(learner, p) is null))
            {
                learner.WithoutGrant.Add(programme);
                IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
                IReadOnlyList<VoucherGrant> pending = index.GrantsOf(learner.LearnerId, programme);
                index.Corrected.Drop(lines);
                string? other = learner.ProgrammeIds.FirstOrDefault(p => index.GrantFor(learner, p) is not null);
                string found = pending.Count == 0
                    ? $"No grant is on record{(other is null ? string.Empty : $" under {programme}")} for {index.Year}."
                    : $"{Text.Named("Grant", pending.Select(g => g.Id))} {Text.Verb(pending.Count)} still pending, not awarded.";
                IReadOnlyList<VoucherGrant> matching = finder.Matching(learner);
                string lookFirst = matching.Count > 0
                    ? $"Look at the award notice and correct {Text.Named("grant", matching.Select(g => g.Id))}, which may be entered under the wrong learner or programme. Do not enter a new grant for it. If the notice does not name this learner"
                    : pending.Count == 0
                    ? "Find the award notice and enter the grant. If there is none"
                    : $"Look for the award notice. If the grant was awarded, mark it active. If it was not";
                log.Add(
                    VoucherCodes.NoGrant,
                    FindingSeverity.Error,
                    [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), .. pending.Select(Ref.Grant)],
                    other is null
                        ? $"Learner {learner.LearnerId} is billed under {programme} without a grant."
                        : $"Learner {learner.LearnerId} is billed in two programmes, {other} and {programme}, and has a grant only in {other}.",
                    $"{found} {(other is null ? "The claim" : $"The claim under {programme}")} is on {Text.Lines(lines)}.{GrantFinder.Hint(matching)}",
                    other is null
                        ? $"{lookFirst}, take the line off the billing{receipts.GoesBack(learner, lines)}."
                        : $"Look at the award notice first. If the learner was awarded {other} only, keep that programme and take the other line off the billing{receipts.GoesBack(learner, lines)}.",
                    Ra12327.FalseClaims);
            }
        }
    }

    public void EndedGrants()
    {
        foreach ((LearnerCase learner, string programme) in Claims().Where(c => !c.Learner.StandingReported))
        {
            VoucherGrant grant = index.GrantFor(learner, programme)!;
            if (grant.Status == GrantStatus.Ended)
            {
                CheckEndedGrant(learner, programme, grant);
            }
        }
    }

    private void CheckEndedGrant(LearnerCase learner, string programme, VoucherGrant grant)
    {
        IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
        RecordRef[] records = [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), Ref.Grant(grant)];
        string problem = $"Learner {learner.LearnerId} is billed on a grant that has ended.";
        string Action() => $"Check the date the grant ended. If it is right, take the line off the billing{receipts.GoesBack(learner, lines)}.";
        DateOnly? cutOff = lines.Max(index.CutOffFor);
        if (grant.EndedOn is not { } ended)
        {
            learner.GrantEndReported.Add(programme);
            log.Add(
                VoucherCodes.GrantEnded,
                FindingSeverity.Warning,
                records,
                problem,
                $"Grant {grant.Id} ended, with no date recorded, so nobody can tell whether that was before the billing cut-off.",
                "Enter the date the grant ended, then check again.",
                Ra12327.FalseClaims);
        }
        else if (learner.Enrolments.All(e => e.EnrolledOn > ended))
        {
            learner.GrantEndReported.Add(programme);
            log.Add(
                VoucherCodes.GrantEnded,
                FindingSeverity.Error,
                records,
                problem,
                $"Grant {grant.Id} ended on {Text.Day(ended)}, before the learner enrolled for {index.Year}.",
                Action(),
                Ra12327.FalseClaims);
        }
        else if (cutOff is { } date && ended < date)
        {
            learner.GrantEndReported.Add(programme);
            log.AddByRule(
                VoucherCodes.GrantEnded,
                index.Programmes[programme].CutOffs,
                "billing cut-off",
                records,
                problem,
                $"Grant {grant.Id} ended on {Text.Day(ended)} and the billing cut-off is {Text.Day(date)}.",
                Action());
        }
        else if (cutOff is null && !IsOnADraft(lines) && index.Programmes.TryGetValue(programme, out VoucherProgramme? known))
        {
            log.Undecided(programme, known.CutOffs, "billing cut-off", records);
        }
    }

    /// <summary>
    /// A grant that ended late enough, or with no cut-off known, may still be billed. While the bill is a draft
    /// somebody can still look, so it is said.
    /// </summary>
    public void EndedGrantsOnDrafts()
    {
        foreach ((LearnerCase learner, string programme) in Claims().Where(c =>
            !c.Learner.StandingReported && !c.Learner.GrantEndReported.Contains(c.Programme) && !c.Learner.CreditVoided.Contains(c.Programme)))
        {
            VoucherGrant grant = index.GrantFor(learner, programme)!;
            IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
            if (grant is not { Status: GrantStatus.Ended, EndedOn: { } ended } || !IsOnADraft(lines))
            {
                continue;
            }

            log.Add(
                VoucherCodes.GrantEnded,
                FindingSeverity.Info,
                [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), Ref.Grant(grant)],
                $"Learner {learner.LearnerId} is on a draft bill and the grant has ended.",
                $"Grant {grant.Id} ended on {Text.Day(ended)}. "
                + (lines.Max(index.CutOffFor) is { } cutOff ? $"That is not before the billing cut-off of {Text.Day(cutOff)}." : "The billing cut-off is not known."),
                "Make sure the learner may still be billed before the bill goes out. If not, take the line off.");
        }
    }

    private static bool IsOnADraft(IEnumerable<VoucherBillingLine> lines) => lines.Any(l => l.Status == BillingLineStatus.Draft);

    public void TwoGrantsForOne()
    {
        foreach (var group in index.Grants
            .Where(g => g.Status == GrantStatus.Active)
            .GroupBy(g => (g.LearnerId, g.ProgrammeId))
            .Where(g => g.Count() > 1))
        {
            log.Add(
                VoucherCodes.TwoGrants,
                FindingSeverity.Warning,
                group.Select(Ref.Grant).Append(Ref.Learner(group.Key.LearnerId)),
                $"Learner {group.Key.LearnerId} has {group.Count()} active grants under {group.Key.ProgrammeId} for {index.Year}.",
                $"The grants are {Text.Ids(group.Select(g => g.Id))}.",
                "Look at the award notice. Keep the grant that is on it and end the other.");
        }
    }

    public void TwoProgrammesForOne()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            List<string> programmes = [.. learner.GrantedProgrammeIds];
            foreach ((string first, string second) in programmes.SelectMany((a, i) => programmes.Skip(i + 1).Select(b => (a, b))))
            {
                List<VoucherProgramme> known = [.. new[] { first, second }.Select(p => index.Programmes.GetValueOrDefault(p)).OfType<VoucherProgramme>()];
                VoucherProgramme? excluding = index.Excluding(first, second);
                if (excluding is null)
                {
                    foreach (VoucherProgramme programme in known.Where(p => !p.MayNotCombineWith.IsKnown))
                    {
                        log.Undecided(programme.Id, programme.MayNotCombineWith, "list of programmes that may not be combined", Ref.Case(learner));
                    }

                    continue;
                }

                learner.TwoProgrammesReported = true;
                DropTheOneOutOfGrade(learner);
                log.AddByRule(
                    VoucherCodes.TwoProgrammes,
                    excluding.MayNotCombineWith,
                    "rule that these programmes exclude each other",
                    Ref.Case(learner),
                    $"Learner {learner.LearnerId} is billed under two programmes in one school year.",
                    $"{Text.LinesFirst([.. learner.LinesOf(first), .. learner.LinesOf(second)])} are under {first} and {second}.",
                    "Look at the award notice first. Keep the programme the learner was awarded, and cancel the line under the other.");
            }
        }
    }

    private void DropTheOneOutOfGrade(LearnerCase learner)
    {
        foreach (string programme in learner.ProgrammeIds.Where(p => !CoversGrade(p, learner.Grades)))
        {
            index.Corrected.Drop(learner.LinesOf(programme));
        }
    }

    private bool CoversGrade(string programmeId, IReadOnlyList<GradeLevel> grades) =>
        !index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme)
        || !programme.Grades.IsKnown
        || programme.Grades.Value.Intersect(grades).Any();

    /// <summary>
    /// A grade below last year's, or three or more above it. One year skipped can be an acceleration, and that is not
    /// asked about.
    /// </summary>
    private void GradesThatDoNotFollow()
    {
        const int tooMany = 3;
        SchoolYear before = new(index.Year.StartYear - 1);
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.GradeReported))
        {
            List<Enrolment> last = [.. index.EnrolmentsOf(learner.LearnerId, before)];
            if (last.Count == 0 || learner.Grades.Any(now => last.Any(e => now.Value >= e.GradeLevel.Value && now.Value - e.GradeLevel.Value < tooMany)))
            {
                continue;
            }

            learner.GradeReported = true;
            log.Add(
                VoucherCodes.GradeDoesNotFollow,
                FindingSeverity.Warning,
                [.. Ref.Case(learner), .. Ref.Enrolments(learner.Enrolments), .. Ref.Enrolments(last)],
                $"The grade of learner {learner.LearnerId} does not follow the grade of {before}.",
                $"The learner was in {string.Join(" and ", last.Select(e => e.GradeLevel).Distinct())} in {before} and is in {learner.GradeText} in {index.Year}.",
                "Check both grades with the learner's report card, and correct the one that is wrong. Then check the grade and the amount on the bill.");
        }
    }

    public void GradeLevels()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            List<VoucherBillingLine> different = [.. learner.Lines.Where(l => !learner.Grades.Contains(l.GradeLevel))];
            if (different.Count == 0)
            {
                continue;
            }

            learner.GradeReported = true;
            different.ForEach(l => index.Corrected.Move(l, learner.Grades[0]));
            log.Add(
                VoucherCodes.GradeDiffers,
                FindingSeverity.Error,
                [.. Ref.Lines(different), Ref.Learner(learner.LearnerId), .. Ref.Enrolments(learner.Enrolments)],
                $"Learner {learner.LearnerId} is billed in the wrong grade level.",
                $"The enrolment says {learner.GradeText}. {Text.LinesFirst(different)} {Text.Verb(different.Count, "says", "say")} {string.Join(" and ", different.Select(l => l.GradeLevel).Distinct())}.",
                "Check the grade level with the registrar, correct the wrong record, and check the amount for that grade.");
        }

        GradesThatDoNotFollow();
        foreach ((LearnerCase learner, string programmeId) in Claims().Where(c => c.Learner is { GradeReported: false, TwoProgrammesReported: false }))
        {
            if (!CoversGrade(programmeId, learner.Grades))
            {
                log.AddByRule(
                    VoucherCodes.GradeNotCovered,
                    index.Programmes[programmeId].Grades,
                    "list of grades",
                    [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId)],
                    $"Learner {learner.LearnerId} is billed under a programme that does not cover the grade.",
                    $"The learner is in {learner.GradeText}, which {programmeId} does not list. The claim is on {Text.Lines(learner.LinesOf(programmeId))}.",
                    "Check which programme the learner was awarded and correct the line.");
            }
        }
    }

    public void CertificateNumbers()
    {
        foreach ((LearnerCase learner, string programme) in Claims().Where(c => !c.Learner.SharesANumber))
        {
            VoucherGrant grant = index.GrantFor(learner, programme)!;
            string? granted = Number.Normal(grant.CertificateNumber);
            List<VoucherBillingLine> different = [.. learner.LinesOf(programme).Where(l => Number.Normal(l.CertificateNumber) != granted)];
            if (different.Count == 0)
            {
                ReportCertificateOnAnotherGrant(learner, grant);
                continue;
            }

            bool contradicts = granted is not null && different.Any(l => Number.Normal(l.CertificateNumber) is not null);
            log.Add(
                VoucherCodes.CertificateDiffers,
                contradicts ? FindingSeverity.Error : FindingSeverity.Warning,
                [.. Ref.Lines(different), Ref.Learner(learner.LearnerId), Ref.Grant(grant)],
                contradicts
                    ? $"The certificate number billed for learner {learner.LearnerId} is not the one on the grant."
                    : $"The certificate number for learner {learner.LearnerId} is on only one of the bill and the grant.",
                $"Compare {Text.Lines(different)} with grant {grant.Id}.",
                "Copy the number from the certificate itself into both records.");
        }
    }

    private void ReportCertificateOnAnotherGrant(LearnerCase learner, VoucherGrant grant)
    {
        List<VoucherGrant> others = Number.Normal(grant.CertificateNumber) is { } number
            ? [.. _unbilledByCertificate[(grant.ProgrammeId, number)].Where(g => g.LearnerId != learner.LearnerId)]
            : [];
        if (others.Count == 0)
        {
            return;
        }

        index.ExplainedGrants.UnionWith(others.Select(g => g.Id));
        log.Add(
            VoucherCodes.CertificateOnAnotherGrant,
            FindingSeverity.Warning,
            [.. Ref.Case(learner), Ref.Grant(grant), .. others.Select(Ref.Grant), .. others.Select(g => Ref.Learner(g.LearnerId))],
            $"The certificate number billed for learner {learner.LearnerId} is also on the grant of another learner.",
            $"{Text.Named("Grant", others.Select(g => g.Id))} of {Text.Named("learner", others.Select(g => g.LearnerId))}, not billed, {Text.Verb(others.Count, "has", "have")} the number of grant {grant.Id}.",
            "Compare both with the certificates. Only one learner can hold it.");
    }

    /// <summary>Claims that stand: the learner is not blocked and has a grant under the programme.</summary>
    public IEnumerable<(LearnerCase Learner, string Programme)> Claims() =>
        index.OpenCases.SelectMany(c => c.GrantedProgrammeIds.Select(p => (c, p)));
}
