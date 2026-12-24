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

        public int Instalments => Lines.Select(l => l.Instalment).Distinct().Count();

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
            $"{string.Join(", ", claim.Lines.Select(l => $"line {l.Id} is PHP {l.Amount}"))}, and the whole grant {claim.Grant.Id} is PHP {claim.Grant.Amount}.",
            "No line may be below zero or larger than the grant, and a grant is more than zero. Cancel the wrong line and make a new one.");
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
        bool isAllAtOnce = numbered.Count == claim.Lines.Count && claim.Instalments < rule.Value && claim.Billed == claim.Grant.Amount;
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
                : $"The whole year of learner {claim.Learner.LearnerId} is billed before the last instalment.",
            outside.Count > 0
                ? $"Line(s) {Text.Lines(outside)} say instalment {string.Join(" and ", outside.Select(l => l.Instalment).Distinct())}, and the programme pays in {rule.Value}."
                : $"Line(s) {Text.Lines(claim.Lines)} already come to the whole grant of PHP {claim.Grant.Amount}, with {claim.Instalments} of {rule.Value} instalments billed.",
            "Correct the instalment number or the amount on the line.");
        return true;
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
            $"Line(s) {Text.Lines(claim.Lines)} come to PHP {claim.Billed} and grant {claim.Grant.Id} is PHP {claim.Grant.Amount}, a difference of PHP {(isOver ? -difference : difference)}.",
            isOver ? $"Check the award notice and correct the bill or the grant.{PaidOver(claim)}" : "Check the award notice. If the grant is right, the school is asking for too little.");
        return true;
    }

    private string PaidOver(Claim claim)
    {
        Centavos over = receipts.Kept(claim.Learner.LearnerId, claim.Programme, claim.Lines) - claim.Grant.Amount;
        return over > Centavos.Zero ? $" If the grant is right, the money above it goes back: PHP {over}." : string.Empty;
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
        if (published.Count == 0 || published.Any(a => a.Amount == grant.Amount))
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
                "Post the subsidy to the accounts, or families may be asked to pay it.");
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
                $"Line(s) {Text.Lines(lines)} were {(paid ? "paid by the programme" : "sent to the programme")}, and the account has no {programme} credit for {index.Year}.",
                "Post the credit. If the family already paid that part, give it back or carry it over.");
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
            $"The account shows PHP {credited} and line(s) {Text.Lines(lines)} come to PHP {billed}.",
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
            $"PHP {reversed} was reversed and not posted again, and line(s) {Text.Lines(lines)} still bill it. {grantNow}",
            drafts.Count > 0
                ? $"If the grant was taken back, take line(s) {Text.Lines(drafts)} off the draft and end the grant. If not, post the credit again."
                : "If the grant was taken back, tell the programme office about the bill and end the grant. If not, post the credit again.");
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
            $"{waiting.Count} learner(s) on a draft bill under {programme} have no subsidy credit for it yet.",
            $"Learner(s) {Text.Ids(waiting.Select(c => c.LearnerId))}. The other {onDraft.Count - waiting.Count} on a draft have theirs.",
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
            $"Learner {own.Key.Learner} has a {own.Key.Programme} subsidy on the account with no active grant and no billing.",
            $"Credit(s) {Text.Ids(own.Select(c => c.Id))} come to PHP {credited}.",
            "Find the grant, or reverse the credit with a dated entry. Nobody will pay the school for it.");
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
                    $"The account has no charges for {index.Year}, and line(s) {Text.Lines(learner.Lines)} bill a subsidy.",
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
        if (excess > Centavos.Zero && !learner.CreditReported)
        {
            log.Add(
                VoucherCodes.AboveCharges,
                FindingSeverity.Warning,
                Ref.Case(learner),
                $"The subsidy and the family together paid more than learner {learner.LearnerId} was charged.",
                $"{evidence} The excess is PHP {excess}.",
                "Return the excess to the family or carry it over, and keep the record of it.");
        }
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
                $"Learner(s) {Text.Ids(_notLinked.Select(n => n.Learner.LearnerId))}. Whether the subsidy is more than the tuition cannot be told.",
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
            "Ask each programme what it covers, and bill or credit no more than the cost.");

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
