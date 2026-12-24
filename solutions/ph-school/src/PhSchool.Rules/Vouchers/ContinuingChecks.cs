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
            if (!index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme) || !Repeats(learner.LearnerId))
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
                log.AddByRule(
                    VoucherCodes.Repeater,
                    rule,
                    "rule on learners who repeat a grade",
                    [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId)],
                    $"Learner {learner.LearnerId} is repeating a grade on a grant that does not allow it.",
                    $"The learner was in {learner.GradeText} in {LastYear} and is again in {index.Year}.",
                    "Check with the programme office whether the grant continues before billing it.");
            }
        }
    }

    public void Transferees()
    {
        foreach ((LearnerCase learner, string programmeId) in grants.Claims())
        {
            if (FromAnotherSchool(learner.LearnerId, programmeId) is not { } record)
            {
                continue;
            }

            if (record.LastSchoolYear == index.Year && record.BilledThere == true)
            {
                ReportTwoSchools(learner, programmeId, record);
                continue;
            }

            if (record.LastSchoolYear == index.Year && record.BilledThere is null)
            {
                ReportUnknownBilling(learner, programmeId, record);
            }

            CheckTransferRule(learner, programmeId, record);
        }
    }

    /// <summary>True when a known rule ends this grant, so leaving it unbilled is right.</summary>
    public bool RuleEndsGrant(string learnerId, VoucherProgramme programme) =>
        (programme.RepeaterMayContinue is { IsKnown: true, Value: false } && Repeats(learnerId))
        || (programme.TransfereeMayContinue is { IsKnown: true, Value: false } && FromAnotherSchool(learnerId, programme.Id) is not null)
        || FromAnotherSchool(learnerId, programme.Id) is { BilledThere: true } record && record.LastSchoolYear == index.Year;

    private TransferRecord? FromAnotherSchool(string learnerId, string programmeId) =>
        _transfers[learnerId].LastOrDefault(t => t.ProgrammeId == programmeId && (t.LastSchoolYear == index.Year || t.LastSchoolYear == LastYear));

    private bool Repeats(string learnerId)
    {
        HashSet<GradeLevel> now = [.. index.EnrolmentsOf(learnerId).Select(e => e.GradeLevel)];
        return index.EnrolmentsOf(learnerId, LastYear).Any(e => now.Contains(e.GradeLevel))
            || _transfers[learnerId].Any(t => t.LastSchoolYear == LastYear && now.Contains(t.GradeLevel));
    }

    private void CheckTransferRule(LearnerCase learner, string programmeId, TransferRecord record)
    {
        if (!index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme))
        {
            return;
        }

        PolicyValue<bool> rule = programme.TransfereeMayContinue;
        if (!rule.IsKnown)
        {
            log.Undecided(programmeId, rule, "rule on learners who transfer", Ref.Lines(learner.LinesOf(programmeId)).Append(Ref.Transfer(record)));
        }
        else if (!rule.Value)
        {
            log.AddByRule(
                VoucherCodes.Transferee,
                rule,
                "rule on learners who transfer",
                [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), Ref.Transfer(record)],
                $"Learner {learner.LearnerId} brought a grant from another school that may not move with the learner.",
                $"Transfer record {record.Id} shows the grant was held at school {record.OtherSchoolId} in {record.LastSchoolYear}.",
                "Check with the programme office whether the grant was moved to this school before billing it.");
        }
    }

    private void ReportTwoSchools(LearnerCase learner, string programmeId, TransferRecord record) =>
        log.Add(
            VoucherCodes.BilledByTwoSchools,
            FindingSeverity.Warning,
            [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), Ref.Transfer(record)],
            $"Learner {learner.LearnerId} is billed by two schools for {index.Year}.",
            $"Transfer record {record.Id} says school {record.OtherSchoolId} already billed {programmeId} for this year. This school's line(s) are {Text.Lines(learner.LinesOf(programmeId))}.",
            "Agree with the other school and the programme office on who bills, before the bill goes out.");

    private void ReportUnknownBilling(LearnerCase learner, string programmeId, TransferRecord record) =>
        log.Add(
            VoucherCodes.InputMissing,
            FindingSeverity.Info,
            [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), Ref.Transfer(record)],
            $"Nobody can tell yet whether another school also billed learner {learner.LearnerId} for {index.Year}.",
            $"Transfer record {record.Id} does not say whether school {record.OtherSchoolId} billed {programmeId}.",
            "Ask that school and note the answer on the transfer record.");
}
