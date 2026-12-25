using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Grants carried into another year or from another school.</summary>
internal sealed class ContinuingChecks(VoucherIndex index, FindingLog log, GrantChecks grants)
{
    private readonly ILookup<string, TransferRecord> _transfers = (index.Records.TransferRecords ?? [])
        .OrderBy(t => t.Id, StringComparer.Ordinal)
        .ToLookup(t => t.LearnerId, StringComparer.Ordinal);

    private SchoolYear LastYear => new(index.Year.StartYear - 1);

    public void Repeaters()
    {
        foreach ((LearnerCase learner, string programmeId) in grants.Claims())
        {
            Repeat repeat = RepeatOf(learner.LearnerId);
            if (repeat == Repeat.No || !index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme))
            {
                continue;
            }

            PolicyValue<bool> rule = programme.RepeaterMayContinue;
            if (!rule.IsKnown)
            {
                log.Undecided(programmeId, rule, "rule on learners who repeat a grade", Ref.Lines(learner.LinesOf(programmeId)));
            }
            else if (!rule.Value)
            {
                ReportRepeater(learner, programmeId, rule, repeat);
            }
        }
    }

    private void ReportRepeater(LearnerCase learner, string programmeId, PolicyValue<bool> rule, Repeat repeat)
    {
        RecordRef[] records = [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId)];
        if (repeat == Repeat.LeftDuringTheYear)
        {
            log.Add(
                VoucherCodes.LeftSameGradeLastYear,
                FindingSeverity.Info,
                records,
                $"Learner {learner.LearnerId} was in the same grade for part of {LastYear}.",
                "The learner left before that year ended, so the records do not say whether this is a repeated grade.",
                "Check with the programme office only if the grant was already used that year.",
                rule.Source);
            return;
        }

        log.AddByRule(
            VoucherCodes.Repeater,
            rule,
            "rule on learners who repeat a grade",
            records,
            $"Learner {learner.LearnerId} is repeating a grade on a grant that does not allow it.",
            repeat == Repeat.Yes
                ? $"The learner was in {learner.GradeText} in {LastYear} and is again in {index.Year}."
                : $"A transfer record puts the learner in {learner.GradeText} at another school in {LastYear}, and the learner is in it again in {index.Year}.",
            "Check with the programme office whether the grant continues before billing it.",
            repeat == Repeat.Yes ? FindingSeverity.Error : FindingSeverity.Warning);
    }

    public void Transferees()
    {
        foreach ((LearnerCase learner, string programmeId) in grants.Claims())
        {
            List<TransferRecord> billedThere = BilledElsewhere(learner.LearnerId, programmeId);
            if (billedThere.Count > 0)
            {
                ReportTwoSchools(learner, programmeId, billedThere);
                continue;
            }

            List<TransferRecord> silent =
            [
                .. _transfers[learner.LearnerId].Where(t =>
                    t.LastSchoolYear == index.Year && t.BilledThere is null && (t.ProgrammeId is null || t.ProgrammeId == programmeId)),
            ];
            if (silent.Count > 0)
            {
                ReportUnknownBilling(learner, programmeId, silent);
            }

            List<TransferRecord> held = HeldElsewhere(learner.LearnerId, programmeId);
            if (held.Count > 0)
            {
                CheckTransferRule(learner, programmeId, held);
            }
        }
    }

    /// <summary>True when a known rule or another school's bill ends this grant here, so leaving it unbilled is right.</summary>
    public bool MayNotBeBilledHere(string learnerId, string programmeId)
    {
        VoucherProgramme? programme = index.Programmes.GetValueOrDefault(programmeId);
        return BilledElsewhere(learnerId, programmeId).Count > 0
            || (programme?.RepeaterMayContinue is { IsKnown: true, Value: false } && RepeatOf(learnerId) is Repeat.Yes or Repeat.SaysAnotherSchool)
            || (programme?.TransfereeMayContinue is { IsKnown: true, Value: false } && HeldElsewhere(learnerId, programmeId).Count > 0);
    }

    /// <summary>
    /// This year's bills by other schools that clash with one here. A record that names no programme still says
    /// that somebody was billed for this learner.
    /// </summary>
    private List<TransferRecord> BilledElsewhere(string learnerId, string programmeId) =>
    [
        .. _transfers[learnerId].Where(t =>
            t.LastSchoolYear == index.Year
            && t.BilledThere == true
            && (t.ProgrammeId is null || t.ProgrammeId == programmeId || index.Excluding(t.ProgrammeId, programmeId) is not null)),
    ];

    private List<TransferRecord> HeldElsewhere(string learnerId, string programmeId) =>
        [.. _transfers[learnerId].Where(t => t.ProgrammeId == programmeId && (t.LastSchoolYear == index.Year || t.LastSchoolYear == LastYear))];

    private Repeat RepeatOf(string learnerId)
    {
        HashSet<GradeLevel> now = [.. index.EnrolmentsOf(learnerId).Select(e => e.GradeLevel)];
        List<Enrolment> sameGrade = [.. index.EnrolmentsOf(learnerId, LastYear).Where(e => now.Contains(e.GradeLevel))];
        if (sameGrade.Any(e => e.Status == EnrolmentStatus.Completed || !VoucherIndex.HasLeft(e)))
        {
            return Repeat.Yes;
        }

        if (_transfers[learnerId].Any(t => t.LastSchoolYear == LastYear && now.Contains(t.GradeLevel)))
        {
            return Repeat.SaysAnotherSchool;
        }

        return sameGrade.Count > 0 ? Repeat.LeftDuringTheYear : Repeat.No;
    }

    private enum Repeat
    {
        No,
        LeftDuringTheYear,
        SaysAnotherSchool,
        Yes,
    }

    private void CheckTransferRule(LearnerCase learner, string programmeId, List<TransferRecord> records)
    {
        if (!index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme))
        {
            return;
        }

        PolicyValue<bool> rule = programme.TransfereeMayContinue;
        if (!rule.IsKnown)
        {
            log.Undecided(programmeId, rule, "rule on learners who transfer", Ref.Lines(learner.LinesOf(programmeId)).Concat(records.Select(Ref.Transfer)));
        }
        else if (!rule.Value)
        {
            log.AddByRule(
                VoucherCodes.Transferee,
                rule,
                "rule on learners who transfer",
                [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), .. records.Select(Ref.Transfer)],
                $"Learner {learner.LearnerId} brought a grant from another school that may not move with the learner.",
                $"{Text.Named("Transfer record", records.Select(r => r.Id))} {Text.Verb(records.Count, "shows", "show")} the grant was held at {Text.Named("school", records.Select(r => r.OtherSchoolId))}.",
                "Check with the programme office whether the grant was moved to this school before billing it.");
        }
    }

    private void ReportTwoSchools(LearnerCase learner, string programmeId, List<TransferRecord> records)
    {
        IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programmeId);
        string schools = Text.Named("school", records.Select(r => r.OtherSchoolId));
        log.Add(
            VoucherCodes.BilledByTwoSchools,
            FindingSeverity.Warning,
            [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), .. records.Select(Ref.Transfer)],
            $"Learner {learner.LearnerId} is billed by two schools for {index.Year}.",
            $"{Text.Named("Transfer record", records.Select(r => r.Id))} {Text.Verb(records.Count, "says", "say")} that {schools} already billed for this learner. This school's claim is on {Text.Lines(lines)}.",
            "Ask the other school which part of the year it billed. If each school billed another instalment, that may be right, so ask the programme office and write down the answer. "
            + "If both billed the same part, agree with the other school and the programme office on whose claim stands"
            + (lines.Any(l => l.Status == BillingLineStatus.Paid) ? ". This school was already paid, so ask the programme office before any money is sent back."
                : lines.Any(l => l.Status == BillingLineStatus.Sent) ? ", and tell the programme office about the bill that was already sent."
                : ", before the bill goes out."));
    }

    private void ReportUnknownBilling(LearnerCase learner, string programmeId, List<TransferRecord> records) =>
        log.Add(
            VoucherCodes.InputMissing,
            FindingSeverity.Info,
            [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), .. records.Select(Ref.Transfer)],
            $"Nobody can tell yet whether another school also billed learner {learner.LearnerId} for {index.Year}.",
            $"{Text.Named("Transfer record", records.Select(r => r.Id))} {Text.Verb(records.Count, "does", "do")} not say whether {Text.Named("school", records.Select(r => r.OtherSchoolId))} billed for the learner.",
            "Ask that school and note the answer on the transfer record.");
}
