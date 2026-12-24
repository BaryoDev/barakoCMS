using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the billed learner was really in the school, and on the day that counts.</summary>
internal sealed class StandingChecks(VoucherIndex index, FindingLog log, GrantFinder finder, AttendanceView attendance)
{
    private const string CutOffLabel = "billing cut-off";

    private int DaysThatCount => index.Records.Settings.AbsentDaysThatCount.Value;

    public void NotEnrolled()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => c.Enrolments.Count == 0))
        {
            learner.Blocked = true;
            index.Corrected.Drop(learner.Lines);
            IReadOnlyList<Enrolment> applications = index.ApplicationsOf(learner.LearnerId);
            string found = applications.Count == 0
                ? $"There is no enrolment for {index.Year}."
                : $"Record(s) {Text.Ids(applications.Select(a => a.Id))} for {index.Year} never became an enrolment.";
            log.Add(
                VoucherCodes.NoEnrolment,
                FindingSeverity.Error,
                [.. Ref.Case(learner), .. Ref.Enrolments(applications)],
                $"Learner {learner.LearnerId} is billed but was not enrolled.",
                $"{found} The billing line(s) are {Text.Lines(learner.Lines)}.{Twins(learner)}{finder.Hint(learner)}",
                "Take the line off the billing, or finish the enrolment if the learner is really here. "
                + "If it was already paid, the money goes back. Attendance and amounts are checked after that.",
                Ra12327.FalseClaims);
        }
    }

    public void NeverAttended()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            int days = attendance.DaysWithoutEverAttending(learner.LearnerId);
            if (days < DaysThatCount)
            {
                continue;
            }

            learner.NeverAttended = true;
            learner.StandingReported = true;
            log.Add(
                VoucherCodes.NeverAttended,
                FindingSeverity.Error,
                Ref.Case(learner),
                $"Learner {learner.LearnerId} is billed but has not attended one day.",
                $"The attendance record shows 0 days present in {days} school days while enrolled. "
                + $"The billing line(s) are {Text.Lines(learner.Lines)}.{Twins(learner)}",
                "Ask the adviser whether this learner ever came. If not, take the line off the billing.",
                Ra12327.FalseClaims);
        }
    }

    public void OnTheCutOff()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported))
        {
            List<Enrolment> undated = [.. learner.Enrolments.Where(e => VoucherIndex.HasLeft(e) && e.LeftOn is null)];
            if (undated.Count == learner.Enrolments.Count)
            {
                ReportMissingLeftDate(learner, undated);
                continue;
            }

            List<VoucherBillingLine> notCovered =
            [
                .. learner.Lines.Where(l => index.CutOffFor(l) is { } cutOff && !learner.Enrolments.Any(e => VoucherIndex.Covers(e, cutOff))),
            ];
            List<VoucherBillingLine> late = [.. notCovered.Where(l => learner.Enrolments.All(e => e.EnrolledOn > index.CutOffFor(l)))];
            ReportOffTheCutOff(learner, late, isLate: true);
            ReportOffTheCutOff(learner, [.. notCovered.Except(late)], isLate: false);
        }
    }

    private void ReportMissingLeftDate(LearnerCase learner, List<Enrolment> undated)
    {
        learner.StandingReported = true;
        log.Add(
            VoucherCodes.LeftDateMissing,
            FindingSeverity.Warning,
            [.. Ref.Case(learner), .. Ref.Enrolments(undated)],
            $"Learner {learner.LearnerId} left the school, and the date is not recorded.",
            $"Enrolment(s) {Text.Ids(undated.Select(e => e.Id))} say the learner left. Nobody can tell whether that was before the billing cut-off.",
            "Enter the date the learner left, then check again.");
    }

    private void ReportOffTheCutOff(LearnerCase learner, List<VoucherBillingLine> lines, bool isLate)
    {
        if (lines.Count == 0)
        {
            return;
        }

        learner.StandingReported = true;
        DateOnly cutOff = index.CutOffFor(lines[0])!.Value;
        string dates = isLate
            ? $"The enrolment date is {Text.Day(learner.Enrolments.Min(e => e.EnrolledOn)!.Value)}"
            : $"The learner left on {Text.Day(learner.Enrolments.Where(e => e.LeftOn is not null).Max(e => e.LeftOn)!.Value)}";
        log.AddByRule(
            isLate ? VoucherCodes.EnrolledLate : VoucherCodes.LeftEarly,
            index.Programmes[lines[0].ProgrammeId].CutOffs,
            CutOffLabel,
            [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), .. Ref.Enrolments(learner.Enrolments)],
            isLate
                ? $"Learner {learner.LearnerId} enrolled after the billing cut-off."
                : $"Learner {learner.LearnerId} had left before the billing cut-off.",
            $"{dates} and the cut-off is {Text.Day(cutOff)}. The billing line(s) are {Text.Lines(lines)}.",
            "Check the date. If it is right, take the line off the billing.");
    }

    public void AttendingUpToTheCutOff()
    {
        if (!attendance.HasAnyRow)
        {
            return;
        }

        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported))
        {
            VoucherBillingLine? last = learner.Lines.Where(l => index.CutOffFor(l) is not null).MaxBy(l => index.CutOffFor(l));
            if (last is null)
            {
                continue;
            }

            DateOnly cutOff = index.CutOffFor(last)!.Value;
            int days = attendance.DaysSinceLastPresent(learner.LearnerId, cutOff);
            if (days < DaysThatCount)
            {
                continue;
            }

            learner.StandingReported = true;
            log.AddByRule(
                VoucherCodes.AttendanceStops,
                index.Programmes[last.ProgrammeId].CutOffs,
                CutOffLabel,
                Ref.Case(learner),
                $"Learner {learner.LearnerId} stopped attending before the billing cut-off.",
                $"The last month with a day present is {Text.Month(attendance.LastMonthPresent(learner.LearnerId)!.Value)}. "
                + $"No day present is recorded in the {days} school days after it, and the cut-off is {Text.Day(cutOff)}.",
                "Ask the adviser. If the learner dropped out, record the date and take the line off. If it was a long absence, keep the excuse letter on file.",
                FindingSeverity.Warning);
        }
    }

    public void WithoutAttendanceRecord()
    {
        if (!attendance.HasAnyRow)
        {
            return;
        }

        List<LearnerCase> without = [.. index.OpenCases.Where(c => !c.StandingReported && !attendance.HasRows(c.LearnerId))];
        foreach (LearnerCase learner in without.Where(c => attendance.SectionHasRows(c.LearnerId)))
        {
            learner.StandingReported = true;
            log.Add(
                VoucherCodes.NoAttendanceRecord,
                FindingSeverity.Warning,
                Ref.Case(learner),
                $"Learner {learner.LearnerId} is billed but is not on any attendance record.",
                "The rest of the section has attendance records and this learner has none.",
                "Ask the adviser whether the learner attends, and add the missing record.",
                Ra12327.FalseClaims);
        }

        foreach (IGrouping<string, LearnerCase> section in without
            .Where(c => !attendance.SectionHasRows(c.LearnerId))
            .GroupBy(c => attendance.SectionOf(c.LearnerId), StringComparer.Ordinal))
        {
            log.Add(
                VoucherCodes.InputMissing,
                FindingSeverity.Info,
                Ref.Cases(section),
                $"Attendance for section {section.Key} has not been supplied.",
                $"It has {section.Count()} billed learner(s), so nobody can see yet whether they attended.",
                "Ask the adviser for the monthly summaries.");
        }
    }

    public void UndecidedStanding()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported))
        {
            bool inDoubt = learner.Enrolments.Any(e => e.LeftOn is not null)
                || attendance.DaysSinceLastPresent(learner.LearnerId, DateOnly.MaxValue) >= DaysThatCount;
            foreach (VoucherBillingLine line in learner.Lines.Where(l => index.CutOffFor(l) is null))
            {
                if (index.Programmes.TryGetValue(line.ProgrammeId, out VoucherProgramme? programme))
                {
                    log.Undecided(programme.Id, programme.CutOffs, CutOffLabel, inDoubt ? Ref.Lines([line]) : []);
                }
            }
        }

        List<Enrolment> undated = [.. index.OpenCases.SelectMany(c => c.Enrolments).Where(e => e.EnrolledOn is null)];
        if (undated.Count > 0)
        {
            log.Add(
                VoucherCodes.EnrolmentDateMissing,
                FindingSeverity.Info,
                Ref.Enrolments(undated),
                $"{undated.Count} enrolment(s) of billed learners have no enrolment date.",
                $"Enrolment(s) {Text.Ids(undated.Select(e => e.Id))}. Whether they enrolled before the cut-off cannot be checked.",
                "Enter the dates.");
        }
    }

    private string Twins(LearnerCase learner)
    {
        List<string> twins =
        [
            .. index.Cases
                .Where(c => c.LearnerId != learner.LearnerId && SamePerson.Looks(c.Learner, learner.Learner))
                .Select(c => c.LearnerId),
        ];
        return twins.Count == 0 ? string.Empty : $" Learner(s) {Text.Ids(twins)}, also billed, have the same name and birth date.";
    }
}
