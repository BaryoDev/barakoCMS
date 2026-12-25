namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the bill, the grant and the learner's account say the same amount.</summary>
internal sealed class MoneyChecks(VoucherIndex index, FindingLog log, GrantChecks grants, Receipts receipts)
{
    private const int EnoughToBlameThePosting = 5;

    private readonly ILookup<(string Learner, string Programme), SubsidyCredit> _posted = (index.Records.SubsidyCredits ?? [])
        .Where(c => c.SchoolYear == index.Year)
        .OrderBy(c => c.Id, StringComparer.Ordinal)
        .ToLookup(c => (c.LearnerId, c.ProgrammeId));

    private readonly HashSet<(string Learner, string Programme)> _withoutReason = [];
    private readonly List<(LearnerCase Learner, string Evidence)> _notLinked = [];

    private IEnumerable<(LearnerCase Learner, string Programme)> Claims() => grants.Claims().Where(c => !c.Learner.BilledTwice);

    public void AgainstTheGrant()
    {
        foreach ((LearnerCase learner, string programme) in Claims())
        {
            Claim claim = new(learner, programme, index.GrantFor(learner, programme)!, learner.LinesOf(programme));
            if (ReportImpossibleAmounts(claim) || ReportWrongInstalments(claim) || ReportDifference(claim))
            {
                learner.AmountReported = true;
                continue;
            }

            CheckPublished(learner, programme, claim.Grant);
        }
    }

    private sealed record Claim(LearnerCase Learner, string Programme, VoucherGrant Grant, IReadOnlyList<VoucherBillingLine> Lines)
    {
        public Centavos Billed { get; } = Total(Lines.Select(l => l.Amount));

        public int Instalments => Lines.Where(l => l.Amount != Centavos.Zero).Select(l => l.Instalment).Distinct().Count();

        public RecordRef[] Records => [.. Ref.Lines(Lines), Ref.Learner(Learner.LearnerId), Ref.Grant(Grant)];
    }

    /// <summary>Lines that are wrong one by one, even when together they come to the grant.</summary>
    private bool ReportImpossibleAmounts(Claim claim)
    {
        List<VoucherBillingLine> tooLarge = [.. claim.Lines.Where(l => l.Amount > claim.Grant.Amount)];
        bool isNothing = claim.Grant.Amount <= Centavos.Zero;
        if (claim.Billed > claim.Grant.Amount || (!isNothing && tooLarge.Count == 0 && !claim.Lines.Any(l => l.Amount.IsNegative)))
        {
            return false;
        }

        foreach (VoucherBillingLine line in claim.Lines)
        {
            index.Corrected.PayAsOthers(line);
        }

        log.Add(
            VoucherCodes.AmountNotPossible,
            tooLarge.Count > 0 && !isNothing ? FindingSeverity.Error : FindingSeverity.Warning,
            claim.Records,
            $"The amounts billed for learner {claim.Learner.LearnerId} cannot be right.",
            $"{string.Join(", ", claim.Lines.Select((l, i) => $"{(i == 0 ? "Line" : "line")} {l.Id} is PHP {l.Amount}"))}, and the whole grant {claim.Grant.Id} is PHP {claim.Grant.Amount}.",
            "Compare the grant and each line with the award notice. No line may be below zero or larger than the grant, and a grant is more than zero. Correct what was typed wrong. A line that was already sent is cancelled and billed again.");
        return true;
    }

    private bool ReportWrongInstalments(Claim claim)
    {
        List<VoucherBillingLine> numbered = [.. claim.Lines.Where(l => l.Instalment is not null)];
        if (numbered.Count == 0 || !index.Programmes.TryGetValue(claim.Programme, out VoucherProgramme? programme))
        {
            return false;
        }

        PolicyValue<int> rule = programme.InstalmentsPerYear;
        if (!rule.IsKnown)
        {
            log.Undecided(claim.Programme, rule, "number of instalments in a year", Ref.Lines(numbered));
            return false;
        }

        List<VoucherBillingLine> outside = [.. numbered.Where(l => l.Instalment < 1 || l.Instalment > rule.Value)];
        bool isAllAtOnce = numbered.Count == claim.Lines.Count && IsAllAtOnce(claim, rule.Value);
        if (outside.Count == 0 && !isAllAtOnce)
        {
            return false;
        }

        if (outside.Count == 0)
        {
            index.Corrected.AddMissing(claim.Programme, claim.Learner.Grades[0], claim.Grant.Amount);
            numbered.ForEach(index.Corrected.PayAsOthers);
        }

        log.AddByRule(
            VoucherCodes.InstalmentWrong,
            rule,
            "number of instalments in a year",
            claim.Records,
            outside.Count > 0
                ? $"Learner {claim.Learner.LearnerId} is billed for an instalment that does not exist."
                : $"The whole year of learner {claim.Learner.LearnerId} is billed on a part of the instalments.",
            outside.Count > 0
                ? $"{Text.LinesFirst(outside)} {Text.Verb(outside.Count, "says", "say")} instalment {string.Join(" and ", outside.Select(l => l.Instalment).Distinct())}, and the programme pays in {rule.Value}."
                : $"{Text.LinesFirst(claim.Lines)} {Text.Verb(claim.Lines.Count, "comes", "come")} to the whole grant of PHP {claim.Grant.Amount}, with an amount on {claim.Instalments} of {rule.Value} instalments.",
            "Correct the instalment number or the amount on the line.");
        return true;
    }

    /// <summary>
    /// The whole grant on a part of the instalments. A learner who came, or got the grant, after the cut-off of the ones
    /// that are not billed is rightly billed for the rest only.
    /// </summary>
    private bool IsAllAtOnce(Claim claim, int instalments)
    {
        if (claim.Billed != claim.Grant.Amount)
        {
            return false;
        }

        List<int> without = [.. Enumerable.Range(1, instalments).Where(n => !claim.Lines.Any(l => l.Instalment == n && l.Amount != Centavos.Zero))];
        return without.Any(n => n == instalments ? !HadGoneBefore(claim, n) : WasHereFor(claim, n));
    }

    private bool HadGoneBefore(Claim claim, int instalment) =>
        index.CutOffFor(claim.Lines[0] with { Instalment = instalment }) is { } cutOff && claim.Learner.Enrolments.All(e => e.LeftOn < cutOff);

    private bool WasHereFor(Claim claim, int instalment) =>
        index.CutOffFor(claim.Lines[0] with { Instalment = instalment }) is { } cutOff
        && claim.Learner.Enrolments.Any(e => VoucherIndex.Covers(e, cutOff))
        && !(claim.Grant.AwardedOn > cutOff);

    /// <summary>Whether a grant of this amount is one of the published ones, or the share of one for the instalments left to a late learner.</summary>
    private bool IsPublished(LearnerCase learner, string programmeId, VoucherGrant grant, PublishedAmount published)
    {
        if (published.Amount == grant.Amount)
        {
            return true;
        }

        if (index.Programmes[programmeId].InstalmentsPerYear is not { IsKnown: true, Value: > 1 } instalments)
        {
            return false;
        }

        Claim claim = new(learner, programmeId, grant, learner.LinesOf(programmeId));
        int open = Enumerable.Range(1, instalments.Value).Count(n => WasHereFor(claim, n) || claim.Lines.Any(l => l.Instalment == n));
        return Math.Abs((grant.Amount.Value * instalments.Value) - (published.Amount.Value * open)) < instalments.Value;
    }

    private bool ReportDifference(Claim claim)
    {
        bool isOver = claim.Billed > claim.Grant.Amount;
        if (claim.Billed == claim.Grant.Amount || (!isOver && !IsWholeYear(claim)))
        {
            return false;
        }

        Centavos difference = claim.Grant.Amount - claim.Billed;
        foreach (VoucherBillingLine line in claim.Lines)
        {
            index.Corrected.Pay(line, line.Amount + difference);
        }

        log.Add(
            VoucherCodes.AmountDiffers,
            isOver ? FindingSeverity.Error : FindingSeverity.Warning,
            claim.Records,
            $"Learner {claim.Learner.LearnerId} is billed {(isOver ? "more" : "less")} than the grant.",
            $"{Text.LinesFirst(claim.Lines)} {Text.Verb(claim.Lines.Count, "comes", "come")} to PHP {claim.Billed} and grant {claim.Grant.Id} is PHP {claim.Grant.Amount}, a difference of PHP {(isOver ? -difference : difference)}.",
            isOver ? $"Check the award notice and correct the bill or the grant.{PaidOver(claim)}" : "Check the award notice. If the grant is right, the school is asking for too little.");
        return true;
    }

    private string PaidOver(Claim claim)
    {
        Centavos over = receipts.Kept(claim.Learner.LearnerId, claim.Programme, claim.Lines) - claim.Grant.Amount;
        return over > Centavos.Zero ? $" If the grant is right and the bank record shows the money, what is above the grant goes back: PHP {over}." : string.Empty;
    }

    private bool IsWholeYear(Claim claim) =>
        claim.Lines.Any(l => l.Instalment is null)
        || (index.Programmes.TryGetValue(claim.Programme, out VoucherProgramme? programme)
            && programme.InstalmentsPerYear.IsKnown
            && claim.Instalments >= programme.InstalmentsPerYear.Value);

    private void CheckPublished(LearnerCase learner, string programmeId, VoucherGrant grant)
    {
        if (learner.GradeReported || !index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme) || !programme.PublishedAmounts.IsKnown)
        {
            return;
        }

        List<PublishedAmount> published = [.. programme.PublishedAmounts.Value.Where(a => learner.Grades.Contains(a.GradeLevel))];
        if (published.Count == 0 || published.Any(a => IsPublished(learner, programmeId, grant, a)))
        {
            return;
        }

        learner.AmountReported = true;
        log.AddByRule(
            VoucherCodes.AmountNotPublished,
            programme.PublishedAmounts,
            "list of amounts",
            [.. Ref.Lines(learner.LinesOf(programmeId)), Ref.Learner(learner.LearnerId), Ref.Grant(grant)],
            $"Grant {grant.Id} of learner {learner.LearnerId} is not an amount the programme pays for the grade.",
            $"It is PHP {grant.Amount}. For {learner.GradeText} the programme pays {string.Join(" or ", published.Select(a => $"PHP {a.Amount} ({a.Label})"))}.",
            "Check the award notice and correct the grant and the bill.");
    }

    public void AgainstTheLedger()
    {
        if (index.Records.SubsidyCredits is null)
        {
            return;
        }

        foreach (IGrouping<string, (LearnerCase Learner, string Programme)> programme in Claims().Where(c => !c.Learner.TwoProgrammesReported).GroupBy(c => c.Programme, StringComparer.Ordinal))
        {
            // What is already reported about the learner or the grant also explains a credit that is gone.
            List<LearnerCase> open = [.. programme.Select(c => c.Learner).Where(c => !ExplainsALostCredit(c, programme.Key))];
            List<LearnerCase> sent = [.. open.Where(c => c.LinesOf(programme.Key).Any(l => l.Status != BillingLineStatus.Draft))];
            List<LearnerCase> never = [.. sent.Where(c => !_posted[(c.LearnerId, programme.Key)].Any())];
            ReportNeverCredited(programme.Key, never, nobody: never.Count == sent.Count && never.Count >= EnoughToBlameThePosting);
            foreach (LearnerCase learner in programme.Select(c => c.Learner))
            {
                List<SubsidyCredit> own = [.. _posted[(learner.LearnerId, programme.Key)]];
                if (ExplainsALostCredit(learner, programme.Key) && Total(own.Select(c => c.Amount)) == Centavos.Zero)
                {
                    learner.CreditReported = true;
                }
                else if (own.Count > 0)
                {
                    CompareCredit(learner, programme.Key, own);
                }
            }

            ReportNotPosted(programme.Key, open);
        }

        HashSet<string> billedProgrammes = [.. index.LiveLines.Select(l => l.ProgrammeId)];
        foreach (IGrouping<(string Learner, string Programme), SubsidyCredit> own in _posted)
        {
            CheckCreditHasAReason(own, isBilling: billedProgrammes.Contains(own.Key.Programme));
        }
    }

    private static bool ExplainsALostCredit(LearnerCase learner, string programme) =>
        learner.StandingReported || learner.GrantEndReported.Contains(programme);

    private void ReportNeverCredited(string programme, List<LearnerCase> never, bool nobody)
    {
        never.ForEach(c => c.CreditReported = true);
        if (nobody)
        {
            log.Add(
                VoucherCodes.NeverCredited,
                FindingSeverity.Warning,
                [Ref.Programme(programme), .. Ref.Cases(never)],
                $"No learner billed under {programme} has the subsidy on their account.",
                $"All {never.Count} billed learners have no subsidy credit for {index.Year}.",
                "Look whether it was posted under another name. If not, post it, or families may be asked to pay it.");
            return;
        }

        foreach (LearnerCase learner in never)
        {
            IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
            bool paid = lines.Any(l => l.Status == BillingLineStatus.Paid);
            log.Add(
                VoucherCodes.NeverCredited,
                FindingSeverity.Warning,
                [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId)],
                $"The subsidy of learner {learner.LearnerId} was never put on the learner's account.",
                $"{Text.LinesFirst(lines)} {Text.Verb(lines.Count, "was", "were")} {(paid ? "paid by the programme" : "sent to the programme")}, and the account has no credit from {programme} for {index.Year}.",
                "Look whether the credit was posted to another learner or under another programme, and correct that. If it is nowhere, post it. Then look at what the family paid. Only what is above its own part is given back or carried over.");
        }
    }

    private void CompareCredit(LearnerCase learner, string programme, List<SubsidyCredit> own)
    {
        IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
        Centavos billed = Total(lines.Select(l => l.Amount));
        Centavos credited = Total(own.Select(c => c.Amount));
        VoucherGrant grant = index.GrantFor(learner, programme)!;

        // With instalments the account may show the whole year at once, only what was sent, or only what was paid.
        Centavos paid = Total(lines.Where(l => l.Status == BillingLineStatus.Paid).Select(l => l.Amount));
        Centavos sent = Total(lines.Where(l => l.Status != BillingLineStatus.Draft).Select(l => l.Amount));
        bool isPart = credited > Centavos.Zero && (credited == paid || credited == sent);
        if (credited == billed || credited == grant.Amount)
        {
            return;
        }

        Centavos reversed = -Total(own.Where(c => c.Amount.IsNegative).Select(c => c.Amount));
        if (reversed > Centavos.Zero && (credited == Centavos.Zero || (credited == sent && reversed == billed - sent)))
        {
            learner.CreditReported = true;
            if (!ExplainsALostCredit(learner, programme))
            {
                ReportVoided(learner, grant, lines, own, reversed);
            }

            return;
        }

        if (isPart)
        {
            return;
        }

        learner.CreditReported = true;
        log.Add(
            VoucherCodes.CreditDiffers,
            FindingSeverity.Warning,
            [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), .. own.Select(c => new RecordRef(RecordKind.SubsidyCredit, c.Id))],
            $"The subsidy on the account of learner {learner.LearnerId} is not the amount billed.",
            $"The account shows PHP {credited} and {Text.Lines(lines)} {Text.Verb(lines.Count, "comes", "come")} to PHP {billed}.",
            "Find which amount matches the award notice and correct the other with a dated entry.");
    }

    private void ReportVoided(LearnerCase learner, VoucherGrant grant, IReadOnlyList<VoucherBillingLine> lines, List<SubsidyCredit> own, Centavos reversed)
    {
        learner.CreditVoided.Add(grant.ProgrammeId);
        List<VoucherBillingLine> drafts = [.. lines.Where(l => l.Status == BillingLineStatus.Draft)];
        string grantNow = grant is { Status: GrantStatus.Ended, EndedOn: { } ended }
            ? $"Grant {grant.Id} ended on {Text.Day(ended)}."
            : $"Grant {grant.Id} is still marked active.";
        log.Add(
            VoucherCodes.CreditVoided,
            FindingSeverity.Warning,
            [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), Ref.Grant(grant), .. own.Select(c => new RecordRef(RecordKind.SubsidyCredit, c.Id))],
            $"The subsidy of learner {learner.LearnerId} was taken off the account and is still on the bill.",
            $"PHP {reversed} was reversed and not posted again, and {Text.Lines(lines)} still {Text.Verb(lines.Count, "bills", "bill")} it. {grantNow}",
            drafts.Count > 0
                ? $"Find out why it was reversed. If the grant was taken back, take {Text.Lines(drafts)} off the draft and end the grant. If not, post the credit again."
                : "Find out why it was reversed. If the grant was taken back, tell the programme office about the bill and end the grant. If not, post the credit again.");
    }

    /// <summary>A credit may wait until the bill is sent, so on a draft it is one note for the programme.</summary>
    private void ReportNotPosted(string programme, List<LearnerCase> learners)
    {
        List<LearnerCase> onDraft = [.. learners.Where(c => c.LinesOf(programme).Any(l => l.Status == BillingLineStatus.Draft))];
        List<LearnerCase> waiting = [.. onDraft.Where(c => !c.CreditReported && IsWaiting(c.LinesOf(programme), [.. _posted[(c.LearnerId, programme)]]))];
        if (waiting.Count == 0)
        {
            return;
        }

        log.Add(
            VoucherCodes.CreditNotPosted,
            FindingSeverity.Info,
            [
                Ref.Programme(programme),
                .. waiting.SelectMany(c => Ref.Lines(c.LinesOf(programme).Where(l => l.Status == BillingLineStatus.Draft)).Append(Ref.Learner(c.LearnerId))),
            ],
            $"{Text.Count(waiting.Count, "learner")} on a draft bill under {programme} {Text.Verb(waiting.Count, "has", "have")} no subsidy credit for it yet.",
            $"{Text.Named("Learner", waiting.Select(c => c.LearnerId))}. The other {onDraft.Count - waiting.Count} on a draft have theirs.",
            "This is fine if the credit is only waiting to be posted. If a grant was taken back, take the line off before the bill goes out.");
    }

    private static bool IsWaiting(IReadOnlyList<VoucherBillingLine> lines, List<SubsidyCredit> own)
    {
        Centavos sent = Total(lines.Where(l => l.Status != BillingLineStatus.Draft).Select(l => l.Amount));
        return own.Count == 0 ? sent == Centavos.Zero : sent > Centavos.Zero && Total(own.Select(c => c.Amount)) == sent;
    }

    private void CheckCreditHasAReason(IGrouping<(string Learner, string Programme), SubsidyCredit> own, bool isBilling)
    {
        Centavos credited = Total(own.Select(c => c.Amount));
        bool isExpected = index.IsBilled(own.Key.Learner, own.Key.Programme)
            || index.GrantsOf(own.Key.Learner, own.Key.Programme).Any(g => g.Status == GrantStatus.Active || (g.Status == GrantStatus.Ended && !isBilling));
        if (credited == Centavos.Zero || isExpected || receipts.IsReported(own.Key.Learner, own.Key.Programme))
        {
            return;
        }

        _withoutReason.Add(own.Key);
        log.Add(
            VoucherCodes.CreditWithoutGrant,
            FindingSeverity.Warning,
            own.Select(c => new RecordRef(RecordKind.SubsidyCredit, c.Id)).Append(Ref.Learner(own.Key.Learner)),
            $"Learner {own.Key.Learner} has a subsidy from {own.Key.Programme} on the account, with no active grant and no billing.",
            $"{Text.Named("Credit", own.Select(c => c.Id))} {Text.Verb(own.Count(), "comes", "come")} to PHP {credited}.",
            "Look for the grant, and whether the credit belongs to another learner or programme. If there is no grant, nobody will pay the school for it, and the credit is reversed with a dated entry.");
    }

    public void AgainstTheCharges()
    {
        if (index.Records.Charges is not { } charges)
        {
            return;
        }

        ILookup<string, SubsidyCredit> credits = _posted.Where(p => !_withoutReason.Contains(p.Key)).SelectMany(p => p).ToLookup(c => c.LearnerId, StringComparer.Ordinal);
        ILookup<string, LearnerCharges> byLearner = charges
            .Where(c => c.SchoolYear == index.Year)
            .ToLookup(c => c.LearnerId, StringComparer.Ordinal);
        foreach (LearnerCase learner in index.OpenCases.Where(c =>
            c is { BilledTwice: false, AmountReported: false, TwoProgrammesReported: false } && c.WithoutGrant.Count == 0))
        {
            Account account = new([.. byLearner[learner.LearnerId]], [.. credits[learner.LearnerId]]);
            if (account.Rows.Count == 0)
            {
                log.Add(
                    VoucherCodes.NoCharges,
                    FindingSeverity.Warning,
                    Ref.Case(learner),
                    $"Learner {learner.LearnerId} is billed to the programme but was never charged tuition.",
                    $"The account has no charges for {index.Year}, and {Text.Lines(learner.Lines)} {Text.Verb(learner.Lines.Count, "bills", "bill")} a subsidy.",
                    "Assess the learner's tuition and fees, then check again.");
                continue;
            }

            if (account.CannotBe)
            {
                log.Add(
                    VoucherCodes.ChargesNotPossible,
                    FindingSeverity.Warning,
                    Ref.Case(learner),
                    $"The account of billed learner {learner.LearnerId} has a total below zero.",
                    account.Describe(),
                    "Correct the entry with the wrong sign. The subsidy is compared with the charges after that.");
                continue;
            }

            CompareCharges(learner, account);
        }

        ReportNotLinked();
        foreach (IGrouping<string, SubsidyCredit> own in credits.Where(c => index.CaseOf(c.Key) is null))
        {
            Account account = new([.. byLearner[own.Key]], [.. own]);
            Centavos excess = Total(own.Select(c => c.Amount)) - account.All;
            if (account.Rows.Count > 0 && !account.CannotBe && excess > Centavos.Zero)
            {
                ReportFundersAbove([Ref.Learner(own.Key)], own.Key, [.. own], account.Describe(), excess);
            }
        }
    }

    private void CompareCharges(LearnerCase learner, Account account)
    {
        Centavos billed = Total(learner.Lines.Select(l => l.Amount));
        List<SubsidyCredit> others = account.Credits.Where(c => !learner.ProgrammeIds.Contains(c.ProgrammeId)).ToList();
        Centavos fromOthers = Total(others.Select(c => c.Amount));
        string evidence = $"{account.Describe()} The billing is PHP {billed}"
            + (others.Count == 0 ? "." : $", and PHP {fromOthers} is credited from {Text.Ids(others.Select(c => c.ProgrammeId))}.");
        if (billed > account.All)
        {
            log.Add(
                VoucherCodes.AboveCharges,
                FindingSeverity.Error,
                Ref.Case(learner),
                $"The subsidy billed for learner {learner.LearnerId} is more than everything the learner was charged.",
                evidence,
                "Check the charges and the discounts. A subsidy cannot be larger than the cost it pays for.");
            return;
        }

        if (billed > account.Tuition && account.NotLinked > Centavos.Zero && billed <= account.Tuition + account.NotLinked && LimitedToTuition(learner) is not null)
        {
            _notLinked.Add((learner, evidence));
        }
        else if (billed > account.Tuition && ReportAboveTuition(learner, evidence))
        {
            return;
        }

        if (billed + fromOthers > account.All)
        {
            ReportFundersAbove(Ref.Case(learner), learner.LearnerId, others, evidence, billed + fromOthers - account.All);
            return;
        }

        Centavos excess = billed + fromOthers + account.Paid - account.All;
        if (excess > Centavos.Zero && learner is { CreditReported: false, ExcessReported: false })
        {
            log.Add(
                VoucherCodes.AboveCharges,
                FindingSeverity.Warning,
                Ref.Case(learner),
                $"The subsidy and the family together paid more than learner {learner.LearnerId} was charged.",
                $"{evidence} The excess is PHP {excess}.",
                "Look at the payments and the charges first. A payment that was entered twice, or that belongs to somebody else, is corrected and nothing is given back. If the family really paid too much, give it back or carry it over, and keep the record of it.");
        }
    }

    /// <summary>
    /// The programme's money entered as a payment of the family. The family then seems to have paid too much, and giving
    /// that back would hand it the programme's money.
    /// </summary>
    public void OfTheProgrammeUnderTheFamily()
    {
        if (index.Records.Charges is not { } charges)
        {
            return;
        }

        ILookup<string, LearnerCharges> rows = charges.Where(c => c.SchoolYear == index.Year).ToLookup(c => c.LearnerId, StringComparer.Ordinal);
        ILookup<string, SubsidyCredit> credits = _posted.SelectMany(p => p).ToLookup(c => c.LearnerId, StringComparer.Ordinal);
        List<UnderTheFamily> found = [];
        foreach (LearnerCase learner in index.OpenCases.Where(c =>
            c is { BilledTwice: false, AmountReported: false, TwoProgrammesReported: false } && c.WithoutGrant.Count == 0))
        {
            Account account = new([.. rows[learner.LearnerId]], [.. credits[learner.LearnerId]]);
            if (account.Rows.Count > 0 && !account.CannotBe && LookUnderTheFamily(learner, account) is { } one)
            {
                found.Add(one);
            }
        }

        if (found.Count >= EnoughToBlameThePosting)
        {
            Centavos all = Total(found.Select(f => f.Missing));
            AddUnderTheFamily(found, $"The payments of {found.Count} learners come to more than the charges, and what the programme paid for them is not on the accounts.", $"Together that is PHP {all}. For example: {found[0].Evidence}");
            return;
        }

        found.ForEach(f => AddUnderTheFamily([f], $"The payments of learner {f.Learner.LearnerId} come to more than the charges, and what the programme paid is not on the account.", f.Evidence));
    }

    private sealed record UnderTheFamily(LearnerCase Learner, List<string> Programmes, Centavos Missing, string Evidence);

    private UnderTheFamily? LookUnderTheFamily(LearnerCase learner, Account account)
    {
        List<(string Programme, Centavos Missing)> notPosted =
        [
            .. learner.GrantedProgrammeIds
                .Where(p => !receipts.IsReported(learner.LearnerId, p))
                .Select(p => (p, Total(learner.LinesOf(p).Select(l => l.ReceivedAmount ?? Centavos.Zero)) - Total(receipts.OnAccount(learner.LearnerId, p).Select(x => x.Amount))))
                .Where(p => p.Item2 > Centavos.Zero),
        ];
        Centavos missing = Total(notPosted.Select(p => p.Missing));
        Centavos fromProgrammes = Total(learner.Lines.Select(l => l.Amount)) + Total(account.Credits.Where(c => !learner.ProgrammeIds.Contains(c.ProgrammeId)).Select(c => c.Amount));
        Centavos excess = fromProgrammes + account.Paid - account.All;
        bool isCredited = index.Records.SubsidyCredits is null || account.Credits.Any(c => learner.ProgrammeIds.Contains(c.ProgrammeId));

        // Where a school keeps no payments of the programme on its accounts, only the exact amount tells anything.
        bool canBe = excess == missing || (excess < missing && notPosted.TrueForAll(p => receipts.AreOnAccounts(p.Programme)));
        return missing <= Centavos.Zero || excess <= Centavos.Zero || fromProgrammes > account.All || !isCredited || !canBe
            ? null
            : new UnderTheFamily(
                learner,
                [.. notPosted.Select(p => p.Programme)],
                missing,
                $"{account.Describe()} {Text.LinesFirst(learner.Lines.Where(l => l.ReceivedAmount is not null))} {Text.Verb(learner.Lines.Count(l => l.ReceivedAmount is not null), "says", "say")} the programme paid PHP {missing} that the account does not show from it. "
                + (excess == missing ? "The excess is the same amount, so it was probably posted as a payment of the family." : $"The excess is PHP {excess}, so some of it may have been posted as a payment of the family."));
    }

    private void AddUnderTheFamily(List<UnderTheFamily> found, string problem, string evidence)
    {
        foreach (UnderTheFamily one in found)
        {
            one.Learner.ExcessReported = true;
            receipts.Report(one.Programmes.Select(p => (one.Learner.LearnerId, p)));
        }

        log.Add(
            VoucherCodes.AboveCharges,
            FindingSeverity.Warning,
            Ref.Cases(found.Select(f => f.Learner)),
            problem,
            evidence,
            "Look at the payments on the account and at the bank record. If one of them is the programme's money, void it and post it as a payment of the programme. Nothing goes back to the family then.");
    }

    /// <summary>A school that types charges without a fee does so for everybody, and that is one thing to put right.</summary>
    private void ReportNotLinked()
    {
        const string action = "Link each charge to its fee in the fee schedule. The subsidy is compared with the tuition after that.";
        if (_notLinked.Count >= EnoughToBlameThePosting)
        {
            log.Add(
                VoucherCodes.ChargesNotLinked,
                FindingSeverity.Warning,
                Ref.Cases(_notLinked.Select(n => n.Learner)),
                $"The charges of {_notLinked.Count} billed learners are not linked to a fee, so their tuition is not known.",
                $"{Text.Named("Learner", _notLinked.Select(n => n.Learner.LearnerId))}. Whether the subsidy is more than the tuition cannot be told.",
                action);
            return;
        }

        foreach ((LearnerCase learner, string evidence) in _notLinked)
        {
            log.Add(
                VoucherCodes.ChargesNotLinked,
                FindingSeverity.Warning,
                Ref.Case(learner),
                $"The charges of learner {learner.LearnerId} are not linked to a fee, so the tuition is not known.",
                evidence,
                action);
        }
    }

    private void ReportFundersAbove(IEnumerable<RecordRef> records, string learnerId, List<SubsidyCredit> credits, string evidence, Centavos excess) =>
        log.Add(
            VoucherCodes.AboveCharges,
            FindingSeverity.Warning,
            records.Concat(credits.Select(c => new RecordRef(RecordKind.SubsidyCredit, c.Id))),
            $"The subsidies of learner {learnerId} together are more than everything the learner was charged.",
            $"{evidence} The excess is PHP {excess}.",
            "Check the charges and the credits first. If they are right, ask each programme what it covers, and bill or credit no more than the cost.");

    /// <summary>One learner's charges for the year, with the credits that have a reason.</summary>
    private sealed record Account(IReadOnlyList<LearnerCharges> Rows, IReadOnlyList<SubsidyCredit> Credits)
    {
        public Centavos Tuition => Total(Rows.Select(c => c.Tuition - c.Discounts));

        /// <summary>Charges that may or may not be tuition, because they point at no fee.</summary>
        public Centavos NotLinked => Total(Rows.Select(c => c.NotLinkedToAFee));

        public Centavos All => Tuition + Total(Rows.Select(c => c.OtherFees)) + NotLinked;

        public Centavos Paid => Total(Rows.Select(c => c.FamilyPaid));

        public bool CannotBe =>
            new Func<LearnerCharges, Centavos>[] { c => c.Tuition, c => c.OtherFees, c => c.Discounts, c => c.NotLinkedToAFee, c => c.FamilyPaid }
                .Any(part => Total(Rows.Select(part)).IsNegative);

        public string Describe() =>
            (NotLinked == Centavos.Zero
                ? $"Tuition less discounts is PHP {Tuition}, and with other fees PHP {All}."
                : $"PHP {NotLinked} of the charges is not linked to a fee, so tuition is not known. All charges less discounts are PHP {All}.")
            + $" The family paid PHP {Paid}.";
    }

    private IEnumerable<VoucherProgramme> ProgrammesOf(LearnerCase learner) =>
        learner.ProgrammeIds.Select(p => index.Programmes.GetValueOrDefault(p)).OfType<VoucherProgramme>();

    private VoucherProgramme? LimitedToTuition(LearnerCase learner) =>
        ProgrammesOf(learner).FirstOrDefault(p => p.Ceiling is { IsKnown: true, Value: SubsidyCeiling.TuitionOnly });

    private bool ReportAboveTuition(LearnerCase learner, string account)
    {
        if (LimitedToTuition(learner) is { } limited)
        {
            log.AddByRule(
                VoucherCodes.AboveCharges,
                limited.Ceiling,
                "rule that the subsidy covers tuition only",
                Ref.Case(learner),
                $"The subsidy billed for learner {learner.LearnerId} is more than the tuition.",
                account,
                "Check the tuition and the discounts, then bill no more than the tuition.");
            return true;
        }

        foreach (VoucherProgramme programme in ProgrammesOf(learner).Where(p => !p.Ceiling.IsKnown))
        {
            log.Undecided(programme.Id, programme.Ceiling, "rule on what the subsidy may cover", Ref.Case(learner));
        }

        return false;
    }

    private static Centavos Total(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, amount) => sum + amount);
}
