using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Money a programme paid for somebody who is on none of its bills.</summary>
internal sealed class UnclaimedMoney(VoucherIndex index, FindingLog log, Receipts receipts, CancelledPaidLines cancelledPaid)
{
    private readonly HashSet<string> _billedProgrammes = [.. index.Records.BillingLines.Where(l => l.SchoolYear == index.Year).Select(l => l.ProgrammeId)];
    private readonly HashSet<(string, string)> _billed = [.. index.AllLiveLines.Select(l => (l.LearnerId, l.ProgrammeId))];

    /// <remarks>
    /// <para><c>Rule</c>: Set when the reason rests on the cut-off, which may be unconfirmed.</para>
    /// <para><c>IsOnlyMissing</c>: True when the learner may well have a right to the money, and only the line is missing.</para>
    /// </remarks>
    private sealed record Reason(string Text, FindingSeverity Severity, PolicyValue? Rule = null, bool IsOnlyMissing = false);

    public void Report()
    {
        ReportSentBackTooMuch();
        foreach ((string learner, string programme) in receipts.People.Where(p => !_billed.Contains(p) && !receipts.IsReported(p.Learner, p.Programme)))
        {
            Centavos kept = receipts.Kept(learner, programme);
            IReadOnlyList<VoucherGrant> grants = index.GrantsOf(learner, programme);
            if (kept <= Centavos.Zero || grants.Any(g => index.ExplainedGrants.Contains(g.Id)))
            {
                continue;
            }

            Reason reason = WhyNot(learner, programme, grants);
            if (reason.IsOnlyMissing && !_billedProgrammes.Contains(programme))
            {
                continue;
            }

            Add(learner, programme, kept, grants, reason);
        }
    }

    /// <summary>Whatever else is wrong with the learner, no more can go back than came in.</summary>
    private void ReportSentBackTooMuch()
    {
        foreach ((string learner, string programme) in receipts.People)
        {
            (Centavos came, Centavos back) = receipts.InAndOut(learner, programme);
            if (back <= came)
            {
                continue;
            }

            receipts.Report([(learner, programme)]);
            log.Add(
                VoucherCodes.SentBackTooMuch,
                FindingSeverity.Warning,
                [Ref.Learner(learner), .. Ref.Payments(receipts.OnAccount(learner, programme))],
                $"More was sent back to {programme} for learner {learner} than came from it.",
                $"{(came == Centavos.Zero ? "Nothing came in" : $"PHP {came} came in")}, and PHP {back} went back. That is PHP {back - came} too much.",
                $"Look at the bank record. If a return was entered twice, void one of them. If it is for another learner or programme, correct the entry. If the money really went out, ask the programme office for it: PHP {back - came}.");
        }
    }

    private void Add(string learner, string programme, Centavos kept, IReadOnlyList<VoucherGrant> grants, Reason reason)
    {
        IReadOnlyList<VoucherBillingLine> cancelled = receipts.OnCancelledLines(learner, programme);
        IReadOnlyList<Enrolment> enrolments = index.EnrolmentsOf(learner);
        IReadOnlyList<VoucherBillingLine> without = cancelled.Count == 0 ? receipts.OnCancelledLinesWithoutAmount(learner, programme) : [];
        receipts.Report([(learner, programme)]);
        index.ExplainedGrants.UnionWith(grants.Select(g => g.Id));
        if (enrolments.Count > 0)
        {
            index.Corrected.AddMissing(programme, enrolments[0].GradeLevel, grants.Count > 0 ? grants[0].Amount : kept);
        }

        RecordRef[] records =
        [
            Ref.Learner(learner), .. Ref.Payments(receipts.OnAccount(learner, programme)), .. Ref.Lines(cancelled), .. Ref.Lines(without), .. grants.Select(Ref.Grant), .. Ref.Enrolments(enrolments),
        ];
        string problem = $"The programme {programme} paid for learner {learner}, who is not on its bill.";
        string evidence = $"PHP {kept} was received and is still here. {reason.Text}"
            + (cancelled.Count == 0 ? string.Empty : $" {Text.LinesFirst(cancelled)} {Text.Verb(cancelled.Count, "was", "were")} cancelled after the money came.")
            + (without.Count == 0 ? string.Empty : $" {Text.LinesFirst(without)} {Text.Verb(without.Count, "was", "were")} cancelled, with no amount received written there.");
        string action = reason.IsOnlyMissing
            ? $"Look first whether the payment belongs to another learner, and correct the entry if so. If it is for this learner, put the learner on the bill it was for. If there is no such bill, the money goes back: PHP {kept}."
            : $"Look first whether the payment was posted to the right learner and programme, and correct the entry if not. If all of it is right, the money goes back: PHP {kept}. Post the return with its day.";
        if (reason.IsOnlyMissing && cancelled.Concat(without).ToList() is { Count: > 0 } lines)
        {
            cancelledPaid.Add(new CancelledPaidLines.Entry(
                learner, lines, CancelledPaidLines.Rest.None, [], kept, records, () => log.Add(VoucherCodes.MoneyWithoutClaim, reason.Severity, records, problem, evidence, action)));
            return;
        }

        if (reason.Rule is { } rule)
        {
            log.AddByRule(VoucherCodes.MoneyWithoutClaim, rule, "billing cut-off", records, problem, evidence, action, reason.Severity);
            return;
        }

        log.Add(VoucherCodes.MoneyWithoutClaim, reason.Severity, records, problem, evidence, action);
    }

    private Reason WhyNot(string learner, string programmeId, IReadOnlyList<VoucherGrant> grants)
    {
        VoucherGrant? grant = grants.Where(g => g.Status != GrantStatus.Pending).OrderBy(g => g.Status == GrantStatus.Active ? 0 : 1).FirstOrDefault();
        if (grant is null)
        {
            string found = grants.Count == 0 ? $"No grant is on record for {index.Year}." : $"{Text.Named("Grant", grants.Select(g => g.Id))} {Text.Verb(grants.Count)} still pending, not awarded.";
            return new Reason(found, _billedProgrammes.Contains(programmeId) ? FindingSeverity.Error : FindingSeverity.Warning);
        }

        IReadOnlyList<Enrolment> enrolments = index.EnrolmentsOf(learner);
        if (enrolments.Count == 0)
        {
            return new Reason($"The learner was not enrolled in {index.Year}.", FindingSeverity.Error);
        }

        if (index.Programmes.GetValueOrDefault(programmeId)?.CutOffs is { IsKnown: true, Value.Count: > 0 } cutOffs)
        {
            DateOnly first = cutOffs.Value.Min(c => c.On);
            DateOnly last = cutOffs.Value.Max(c => c.On);
            if (enrolments.All(e => e.LeftOn < first))
            {
                Enrolment left = enrolments.MaxBy(e => e.LeftOn)!;
                string how = left.Status == EnrolmentStatus.Cancelled ? "The enrolment was cancelled" : "The learner left";
                return new Reason($"{how} on {Text.Day(left.LeftOn!.Value)}, before the billing cut-off of {Text.Day(first)}.", FindingSeverity.Error, cutOffs);
            }

            if (enrolments.All(e => e.EnrolledOn > last))
            {
                return new Reason($"The learner enrolled on {Text.Day(enrolments.Min(e => e.EnrolledOn)!.Value)}, after the billing cut-off of {Text.Day(last)}.", FindingSeverity.Error, cutOffs);
            }

            if (grant is { Status: GrantStatus.Ended, EndedOn: { } ended } && ended < first)
            {
                return new Reason($"Grant {grant.Id} ended on {Text.Day(ended)}, before the billing cut-off of {Text.Day(first)}.", FindingSeverity.Error, cutOffs);
            }
        }

        return new Reason(
            $"The learner was enrolled, and grant {grant.Id} {(grant.Status == GrantStatus.Active ? "is active" : "has ended")}.", FindingSeverity.Warning, IsOnlyMissing: true);
    }
}
