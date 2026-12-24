namespace PhSchool.Rules.Vouchers;

/// <summary>Whether the bill, the grant and the learner's account say the same amount.</summary>
internal sealed class MoneyChecks(VoucherIndex index, FindingLog log, GrantChecks grants)
{
    private const int EnoughToBlameThePosting = 5;

    private IEnumerable<(LearnerCase Learner, string Programme)> Claims() => grants.Claims().Where(c => !c.Learner.BilledTwice);

    public void AgainstTheGrant()
    {
        foreach ((LearnerCase learner, string programme) in Claims())
        {
            VoucherGrant grant = index.GrantFor(learner, programme)!;
            IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
            Centavos billed = Total(lines.Select(l => l.Amount));
            if (billed == grant.Amount || (billed < grant.Amount && !IsWholeYear(programme, lines)))
            {
                CheckPublished(learner, programme, grant);
                continue;
            }

            learner.AmountReported = true;
            foreach (VoucherBillingLine line in lines)
            {
                index.Corrected.Pay(line, line.Amount + grant.Amount - billed);
            }

            bool over = billed > grant.Amount;
            log.Add(
                VoucherCodes.AmountDiffers,
                over ? FindingSeverity.Error : FindingSeverity.Warning,
                [.. Ref.Lines(lines), Ref.Learner(learner.LearnerId), Ref.Grant(grant)],
                $"Learner {learner.LearnerId} is billed {(over ? "more" : "less")} than the grant.",
                $"Line(s) {Text.Lines(lines)} come to PHP {billed} and grant {grant.Id} is PHP {grant.Amount}, a difference of PHP {(over ? billed - grant.Amount : grant.Amount - billed)}.",
                over ? "Check the award notice and correct the bill or the grant." : "Check the award notice. If the grant is right, the school is asking for too little.");
        }
    }

    private bool IsWholeYear(string programmeId, IReadOnlyList<VoucherBillingLine> lines)
    {
        if (lines.Any(l => l.Instalment is null))
        {
            return true;
        }

        if (!index.Programmes.TryGetValue(programmeId, out VoucherProgramme? programme))
        {
            return false;
        }

        if (programme.InstalmentsPerYear.IsKnown)
        {
            return lines.Select(l => l.Instalment).Distinct().Count() >= programme.InstalmentsPerYear.Value;
        }

        log.Undecided(programmeId, programme.InstalmentsPerYear, "number of instalments in a year", Ref.Lines(lines));
        return false;
    }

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
        if (index.Records.SubsidyCredits is not { } credits)
        {
            return;
        }

        ILookup<(string, string), SubsidyCredit> posted = credits
            .Where(c => c.SchoolYear == index.Year)
            .OrderBy(c => c.Id, StringComparer.Ordinal)
            .ToLookup(c => (c.LearnerId, c.ProgrammeId));
        foreach (IGrouping<string, (LearnerCase Learner, string Programme)> programme in Claims().Where(c => !c.Learner.TwoProgrammesReported).GroupBy(c => c.Programme, StringComparer.Ordinal))
        {
            List<LearnerCase> sent = [.. programme.Select(c => c.Learner).Where(c => c.LinesOf(programme.Key).Any(l => l.Status is BillingLineStatus.Sent or BillingLineStatus.Paid))];
            List<LearnerCase> never = [.. sent.Where(c => !posted[(c.LearnerId, programme.Key)].Any())];
            ReportNeverCredited(programme.Key, never, nobody: never.Count == sent.Count && never.Count >= EnoughToBlameThePosting);
            foreach (LearnerCase learner in programme.Select(c => c.Learner))
            {
                List<SubsidyCredit> own = [.. posted[(learner.LearnerId, programme.Key)]];
                if (own.Count > 0)
                {
                    CompareCredit(learner, programme.Key, own);
                }
            }
        }

        foreach (IGrouping<(string Learner, string Programme), SubsidyCredit> own in posted)
        {
            CheckCreditHasAReason(own);
        }
    }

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

        // Billing by instalment while the account already shows the whole year is normal.
        if (credited == billed || credited == grant.Amount)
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

    private void CheckCreditHasAReason(IGrouping<(string Learner, string Programme), SubsidyCredit> own)
    {
        Centavos credited = Total(own.Select(c => c.Amount));
        List<VoucherBillingLine> bill = [.. index.LiveLines.Where(l => l.ProgrammeId == own.Key.Programme)];
        bool isExpected = bill.Any(l => l.LearnerId == own.Key.Learner)
            || index.GrantsOf(own.Key.Learner, own.Key.Programme).Any(g => g.Status == GrantStatus.Active || (g.Status == GrantStatus.Ended && bill.Count == 0));
        if (credited == Centavos.Zero || isExpected)
        {
            return;
        }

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

        ILookup<string, LearnerCharges> byLearner = charges
            .Where(c => c.SchoolYear == index.Year)
            .ToLookup(c => c.LearnerId, StringComparer.Ordinal);
        foreach (LearnerCase learner in index.OpenCases.Where(c =>
            c is { BilledTwice: false, AmountReported: false, TwoProgrammesReported: false } && c.WithoutGrant.Count == 0))
        {
            List<LearnerCharges> own = [.. byLearner[learner.LearnerId]];
            if (own.Count == 0)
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

            CompareCharges(learner, own);
        }
    }

    private void CompareCharges(LearnerCase learner, List<LearnerCharges> own)
    {
        Centavos billed = Total(learner.Lines.Select(l => l.Amount));
        Centavos tuition = Total(own.Select(c => c.Tuition - c.Discounts));
        Centavos all = tuition + Total(own.Select(c => c.OtherFees));
        Centavos paid = Total(own.Select(c => c.FamilyPaid));
        string account = $"Tuition less discounts is PHP {tuition}, and with other fees PHP {all}. The billing is PHP {billed} and the family paid PHP {paid}.";
        if (billed > all)
        {
            log.Add(
                VoucherCodes.AboveCharges,
                FindingSeverity.Error,
                Ref.Case(learner),
                $"The subsidy billed for learner {learner.LearnerId} is more than everything the learner was charged.",
                account,
                "Check the charges and the discounts. A subsidy cannot be larger than the cost it pays for.");
            return;
        }

        if (billed > tuition && ReportAboveTuition(learner, account))
        {
            return;
        }

        if (billed + paid > all && !learner.CreditReported)
        {
            log.Add(
                VoucherCodes.AboveCharges,
                FindingSeverity.Warning,
                Ref.Case(learner),
                $"The subsidy and the family together paid more than learner {learner.LearnerId} was charged.",
                $"{account} The excess is PHP {billed + paid - all}.",
                "Return the excess to the family or carry it over, and keep the record of it.");
        }
    }

    private bool ReportAboveTuition(LearnerCase learner, string account)
    {
        List<VoucherProgramme> programmes = [.. learner.ProgrammeIds.Select(p => index.Programmes.GetValueOrDefault(p)).OfType<VoucherProgramme>()];
        if (programmes.FirstOrDefault(p => p.Ceiling is { IsKnown: true, Value: SubsidyCeiling.TuitionOnly }) is { } limited)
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

        foreach (VoucherProgramme programme in programmes.Where(p => !p.Ceiling.IsKnown))
        {
            log.Undecided(programme.Id, programme.Ceiling, "rule on what the subsidy may cover", Ref.Case(learner));
        }

        return false;
    }

    private static Centavos Total(IEnumerable<Centavos> amounts) => amounts.Aggregate(Centavos.Zero, (sum, amount) => sum + amount);
}
