using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the billed learner was really in the school, and on the day that counts.</summary>
internal sealed class StandingChecks(VoucherIndex index, FindingLog log, GrantFinder finder, AttendanceView attendance, Receipts receipts)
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
                : $"{Text.Named("Record", applications.Select(a => a.Id))} for {index.Year} never became an enrolment.";
            log.Add(
                VoucherCodes.NoEnrolment,
                FindingSeverity.Error,
                [.. Ref.Case(learner), .. Ref.Enrolments(applications)],
                $"Learner {learner.LearnerId} is billed but was not enrolled.",
                $"{found} The claim is on {Text.Lines(learner.Lines)}.{OtherYear(learner)}{Twins(learner)}{finder.Hint(learner)}",
                $"Ask the registrar whether the learner is really here, and finish the enrolment if so. If not, take the line off the billing{receipts.GoesBack(learner, learner.Lines)}. "
                + "Attendance and amounts are checked after that.",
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
                $"No day present is recorded in {days} school days while enrolled. "
                + $"The claim is on {Text.Lines(learner.Lines)}.{Twins(learner)}",
                $"Ask the adviser whether this learner ever came, and whether the attendance was entered for the right learner. If the learner never came, take the line off the billing{receipts.GoesBack(learner, learner.Lines)}.",
                Ra12327.FalseClaims);
        }
    }

    public void OnTheCutOff()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported))
        {
            List<Enrolment> undated = [.. learner.Enrolments.Where(VoucherIndex.HasNoKnownEnd)];
            List<Enrolment> dated = [.. learner.Enrolments.Except(undated)];
            List<VoucherBillingLine> notCovered =
            [
                .. learner.Lines.Where(l => index.CutOffFor(l) is { } cutOff && !dated.Any(e => VoucherIndex.Covers(e, cutOff))),
            ];
            bool isUnclear = notCovered.Any(l => undated.Any(e => VoucherIndex.Covers(e, index.CutOffFor(l)!.Value)));
            if (dated.Count == 0 || isUnclear)
            {
                ReportMissingLeftDate(learner, undated);
                continue;
            }

            List<VoucherBillingLine> late = [.. notCovered.Where(l => learner.Enrolments.All(e => e.EnrolledOn > index.CutOffFor(l)))];
            ReportOffTheCutOff(learner, late, isLate: true);
            ReportOffTheCutOff(learner, [.. notCovered.Except(late)], isLate: false);
        }
    }

    private void ReportMissingLeftDate(LearnerCase learner, List<Enrolment> undated)
    {
        learner.StandingReported = true;
        bool isCancelled = undated.All(e => e.Status == EnrolmentStatus.Cancelled);
        log.Add(
            VoucherCodes.LeftDateMissing,
            FindingSeverity.Warning,
            [.. Ref.Case(learner), .. Ref.Enrolments(undated)],
            isCancelled
                ? $"The enrolment of learner {learner.LearnerId} was cancelled, and the date is not recorded."
                : $"Learner {learner.LearnerId} left the school, and the date is not recorded.",
            $"{Text.Named("Enrolment", undated.Select(e => e.Id))} {(isCancelled ? Text.Verb(undated.Count, "was cancelled", "were cancelled") : Text.Verb(undated.Count, "says the learner left", "say the learner left"))}. Nobody can tell whether that was before the billing cut-off.",
            $"Enter the date {(isCancelled ? "it was cancelled" : "the learner left")}, then check again.");
    }

    private void ReportOffTheCutOff(LearnerCase learner, List<VoucherBillingLine> lines, bool isLate)
    {
        if (lines.Count == 0)
        {
            return;
        }

        learner.StandingReported = true;
        DateOnly cutOff = index.CutOffFor(lines[0])!.Value;
        (string code, string problem, string dates) = isLate ? CameLate(learner) : WentEarly(learner, cutOff);
        log.AddByRule(
            code,
            index.Programmes[lines[0].ProgrammeId].CutOffs,
            CutOffLabel,
            [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), .. Ref.Enrolments(learner.Enrolments)],
            problem,
            $"{dates} and the cut-off is {Text.Day(cutOff)}. The claim is on {Text.Lines(lines)}.",
            $"Check the date. If it is right, take the line off the billing{receipts.GoesBack(learner, lines)}.");
    }

    private static (string Code, string Problem, string Dates) CameLate(LearnerCase learner) =>
    (
        VoucherCodes.EnrolledLate,
        $"Learner {learner.LearnerId} enrolled after the billing cut-off.",
        $"The enrolment date is {Text.Day(learner.Enrolments.Min(e => e.EnrolledOn)!.Value)}");

    private static (string Code, string Problem, string Dates) WentEarly(LearnerCase learner, DateOnly cutOff)
    {
        Enrolment last = learner.Enrolments.Where(e => e.LeftOn < cutOff).MaxBy(e => e.LeftOn)!;
        string on = Text.Day(last.LeftOn!.Value);
        return last.Status == EnrolmentStatus.Cancelled
            ? (VoucherCodes.EnrolmentCancelled,
                $"The enrolment of learner {learner.LearnerId} was cancelled before the billing cut-off.",
                $"It was cancelled on {on}")
            : (VoucherCodes.LeftEarly, $"Learner {learner.LearnerId} had left before the billing cut-off.", $"The learner left on {on}");
    }

    public void PresentAfterLeaving()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported && c.Enrolments.All(e => e.LeftOn is not null)))
        {
            Enrolment last = learner.Enrolments.MaxBy(e => e.LeftOn)!;
            IReadOnlyList<DateOnly> months = attendance.MonthsPresentAfter(learner.LearnerId, last.LeftOn!.Value);
            if (months.Count == 0)
            {
                continue;
            }

            learner.StandingReported = true;
            log.Add(
                VoucherCodes.PresentAfterLeaving,
                FindingSeverity.Warning,
                [.. Ref.Case(learner), .. Ref.Enrolments([last])],
                $"Learner {learner.LearnerId} is marked as left and is on later attendance sheets.",
                $"Enrolment {last.Id} ended on {Text.Day(last.LeftOn.Value)}, and days present are recorded in {Text.Ids(months.Select(Text.Month))}.",
                "Ask the adviser whether the learner is still here. If so, take the leaving date off the enrolment. If not, correct the sheets, and look whether the days belong to another learner.",
                Ra12327.FalseClaims);
        }
    }

    /// <summary>The section filed its months up to the cut-off, and this learner first came after it.</summary>
    public void AttendingOnlyAfterTheCutOff()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported && attendance.FirstMonthPresent(c.LearnerId) is not null))
        {
            DateOnly first = attendance.FirstMonthPresent(learner.LearnerId)!.Value;
            List<VoucherBillingLine> early = [.. learner.Lines.Where(l => index.CutOffFor(l) < first)];
            if (early.Count == 0)
            {
                continue;
            }

            DateOnly cutOff = early.Max(l => index.CutOffFor(l)!.Value);
            int days = attendance.DaysBeforeFirstPresent(learner.LearnerId, cutOff);
            if (days < DaysThatCount)
            {
                continue;
            }

            learner.StandingReported = true;
            log.AddByRule(
                VoucherCodes.AttendanceStartsLate,
                index.Programmes[early[0].ProgrammeId].CutOffs,
                CutOffLabel,
                Ref.Case(learner),
                $"Learner {learner.LearnerId} is billed for a cut-off before the first day present.",
                $"The first month with a day present is {Text.Month(first)}. No day present is recorded in the {days} school days before it, and the cut-off is {Text.Day(cutOff)}. The claim is on {Text.Lines(early)}.",
                $"Ask the adviser when the learner first came. If it was after the cut-off, correct the enrolment date and take the line off the billing{receipts.GoesBack(learner, early)}. If the learner was here before, add the missing attendance.",
                FindingSeverity.Warning);
        }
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
        foreach (LearnerCase learner in without.Where(c => attendance.SectionHasRowsWhileHere(c.LearnerId)))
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
                $"Attendance for {attendance.SectionInWords(section.First().LearnerId)} has not been supplied.",
                $"It has {Text.Count(section.Count(), "billed learner")}, so nobody can see yet whether they attended.",
                "Ask the adviser for the monthly summaries.");
        }
    }

    public void AttendanceThatCannotBe()
    {
        foreach (IGrouping<string, (LearnerCase Learner, IReadOnlyList<DateOnly> Months)> section in index.OpenCases
            .Where(c => !c.NeverAttended)
            .Select(c => (Learner: c, Months: attendance.ImpossibleMonths(c.LearnerId)))
            .Where(x => x.Months.Count > 0)
            .GroupBy(x => attendance.SectionOf(x.Learner.LearnerId), StringComparer.Ordinal))
        {
            log.Add(
                VoucherCodes.AttendanceNotPossible,
                FindingSeverity.Warning,
                Ref.Cases(section.Select(x => x.Learner)),
                $"Attendance of {attendance.SectionInWords(section.First().Learner.LearnerId)} shows numbers that cannot be true for {Text.Count(section.Count(), "billed learner")}.",
                $"{Text.Named("Learner", section.Select(x => x.Learner.LearnerId))}, {Text.Named("month", section.SelectMany(x => x.Months).Select(Text.Month))}. "
                + "There are more days present than school days, two different rows for one month, or a month outside the school year.",
                "Ask the adviser for the sheet and correct the rows, then check again.");
        }
    }

    public void OverlappingEnrolments()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            List<Enrolment> known = [.. learner.Enrolments.Where(e => !VoucherIndex.HasNoKnownEnd(e) && e.Status != EnrolmentStatus.Cancelled)];
            List<Enrolment> overlapping = [.. known.Where(e => known.Any(other => other != e && Overlap(e, other)))];
            if (overlapping.Count == 0)
            {
                continue;
            }

            log.Add(
                VoucherCodes.TwoEnrolments,
                FindingSeverity.Warning,
                [Ref.Learner(learner.LearnerId), .. Ref.Enrolments(overlapping)],
                $"Learner {learner.LearnerId} is enrolled twice at the same time in {index.Year}.",
                $"Enrolments {Text.Ids(overlapping.Select(e => e.Id))} overlap, in {learner.GradeText}.",
                "Look which one is right. Enter the date the first one ended, or cancel the one that was entered by mistake.");
        }
    }

    private static bool Overlap(Enrolment a, Enrolment b) =>
        (a.LeftOn is null || b.EnrolledOn is null || b.EnrolledOn < a.LeftOn)
        && (b.LeftOn is null || a.EnrolledOn is null || a.EnrolledOn < b.LeftOn);

    public void UndecidedStanding()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.StandingReported))
        {
            bool inDoubt = learner.Enrolments.Any(VoucherIndex.HasLeft)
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
                $"{Text.Count(undated.Count, "enrolment")} of billed learners {Text.Verb(undated.Count, "has", "have")} no enrolment date.",
                $"{Text.Named("Enrolment", undated.Select(e => e.Id))}. Whether they enrolled before the cut-off cannot be checked.",
                "Enter the dates.");
        }
    }

    private string OtherYear(LearnerCase learner)
    {
        List<string> dated = [.. learner.Lines.Select(l => l.Id).Where(index.BillYears.IsAdopted)];
        return dated.Count == 0 ? string.Empty : $" {Text.Named("Line", dated)} {Text.Verb(dated.Count)} also dated another school year.";
    }

    private string Twins(LearnerCase learner)
    {
        List<string> twins = [.. index.BilledLookAlikes(learner.LearnerId).Select(c => c.LearnerId)];
        return twins.Count == 0 ? string.Empty : $" {Text.Named("Learner", twins)}, also billed, {Text.Verb(twins.Count, "has", "have")} the same name and birth date.";
    }
}
