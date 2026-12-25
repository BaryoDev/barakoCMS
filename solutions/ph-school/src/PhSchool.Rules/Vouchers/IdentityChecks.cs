using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>Who is on the bill, and whether the same child is there twice.</summary>
internal sealed class IdentityChecks(VoucherIndex index, FindingLog log, GrantFinder finder, Receipts receipts)
{
    private const int MostSentences = 5;

    private Birthdays? _birthdays;

    private readonly ILookup<string, string> _notBilledByLrn = index.Learners.Keys
        .Where(id => index.CaseOf(id) is null && index.WellFormedLrn(id) is not null)
        .ToLookup(id => index.WellFormedLrn(id)!, StringComparer.Ordinal);

    /// <summary>Asked for only after the checks that leave learners out of it.</summary>
    private Birthdays Birthdays => _birthdays ??= new Birthdays(index);

    public void UnknownLearners()
    {
        foreach (LearnerCase learner in index.Cases.Where(c => c.Learner is null))
        {
            learner.Blocked = true;
            index.Corrected.Drop(learner.Lines);
            log.Add(
                VoucherCodes.UnknownLearner,
                FindingSeverity.Error,
                Ref.Case(learner),
                "A learner is billed who is not in the school's learner list.",
                $"{Text.LinesFirst(learner.Lines)} {Text.Verb(learner.Lines.Count, "names", "name")} learner {learner.LearnerId}, and no such record exists.{finder.Hint(learner)}",
                $"Find out who the line is for, and correct it. Only if it is for nobody in the school, take it off the billing{receipts.GoesBack(learner, learner.Lines)}.",
                Ra12327.FalseClaims);
        }
    }

    /// <summary>Different learner records that carry the same LRN or the same certificate number on the bill.</summary>
    public void SharedNumbers()
    {
        List<LearnerCase> open = [.. index.OpenCases];
        Dictionary<LearnerCase, HashSet<string>> keys = open.ToDictionary(c => c, KeysOf);
        foreach (List<LearnerCase> group in Grouping.Connected(open, c => keys[c]))
        {
            ReportSharedNumber(group, keys);
        }
    }

    private void ReportSharedNumber(List<LearnerCase> group, Dictionary<LearnerCase, HashSet<string>> keys)
    {
        List<string> shared = [.. group.SelectMany(c => keys[c]).GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key)];
        bool sameLrn = shared.Any(k => k.StartsWith("lrn ", StringComparison.Ordinal));
        bool sameCertificate = shared.Any(k => k.StartsWith("certificate ", StringComparison.Ordinal));
        string number = (sameLrn, sameCertificate) switch
        {
            (true, true) => "LRN and certificate number",
            (true, false) => "LRN",
            _ => "certificate number",
        };

        if (sameLrn && !sameCertificate && AreSwapped(group))
        {
            ReportSwapped(group);
            return;
        }

        LearnerCase kept = group.OrderBy(c => c.Enrolments.Count > 0 ? 0 : 1).ThenBy(c => HasGrant(c) ? 0 : 1).First();
        bool samePerson = false;
        foreach (LearnerCase learner in group)
        {
            learner.SharesANumber = true;
            bool looksSame = learner != kept && index.LooksLikeOneChild(learner.LearnerId, kept.LearnerId);
            samePerson |= looksSame;
            learner.Blocked = learner.Enrolments.Count == 0 || looksSame;
            if (learner.Blocked)
            {
                index.Corrected.Drop(learner.Lines);
            }
        }

        string? whose = samePerson ? null : WhoseLrn(group);
        log.Add(
            sameLrn ? VoucherCodes.SameLrn : VoucherCodes.SameCertificate,
            FindingSeverity.Error,
            Ref.Cases(group),
            $"The same {number} is billed for {group.Count} different learner records.",
            $"Learners {Text.Ids(group.Select(c => c.LearnerId))}, on {Text.Lines(group.SelectMany(c => c.Lines))}. "
            + (samePerson ? "Name and birth date also match, so this looks like one child entered twice." : whose ?? (group.Any(c => c != kept && index.AreTwoChildren(c.LearnerId, kept.LearnerId))
                ? "Somebody compared them and wrote down that they are two children, so one number was probably typed wrong."
                : "Names or birth dates differ, so one number was probably typed wrong.")),
            samePerson ? $"Compare the birth certificates first. If it is one child, keep one record, cancel the other line, and check again. Learner {kept.LearnerId} is the more complete one. If they are two children, correct the number that is wrong."
            : whose is null ? "Compare each number with the original paper and correct the wrong one, then check again."
            : "Check it with each learner's official record. Then put the learner's own LRN on the line, and check again.");
    }

    /// <summary>Says whose LRN a line carries, or null when no line carries the number on record for another learner of the group.</summary>
    private static string? WhoseLrn(List<LearnerCase> members)
    {
        ILookup<string?, LearnerCase> byRecord = members.ToLookup(c => Number.Normal(c.Learner?.Lrn), StringComparer.Ordinal);
        List<string> sentences =
        [
            .. from learner in members
               from line in learner.Lines
               let billed = Number.Normal(line.Lrn)
               where billed is not null && billed != Number.Normal(learner.Learner?.Lrn)
               let owner = byRecord[billed].FirstOrDefault()
               where owner is not null
               group line.Id by (Learner: learner.LearnerId, Owner: owner.LearnerId) into lines
               select $"{Text.Named("Line", lines)} of learner {lines.Key.Learner} {Text.Verb(lines.Count(), "carries", "carry")} the LRN that is on record for learner {lines.Key.Owner}.",
        ];
        return sentences.Count switch
        {
            0 => null,
            <= MostSentences => string.Join(' ', sentences),
            _ => $"{string.Join(' ', sentences.Take(MostSentences))} The same is true of {sentences.Count - MostSentences} more.",
        };
    }

    /// <summary>Learners who are each billed with the LRN of another of them, and nobody with a number from outside.</summary>
    private static bool AreSwapped(List<LearnerCase> group)
    {
        List<string?> recorded = [.. group.Select(c => Number.Normal(c.Learner?.Lrn))];
        List<string?> billed = [.. group.Select(c => c.Lines.Select(l => Number.Normal(l.Lrn)).Distinct().ToList() is [var one] ? one : null)];
        return !billed.Contains(null)
            && !recorded.Contains(null)
            && recorded.Distinct().Count() == group.Count
            && billed.ToHashSet().SetEquals(recorded);
    }

    private void ReportSwapped(List<LearnerCase> group)
    {
        group.ForEach(c => c.SharesANumber = true);
        log.Add(
            VoucherCodes.LrnSwapped,
            FindingSeverity.Error,
            Ref.Cases(group),
            $"Learners {Text.Ids(group.Select(c => c.LearnerId))} are billed with each other's LRN.",
            WhoseLrn(group)!,
            "Check the numbers with each learner's official record. If the learner records are right, exchange the numbers on the bill. If the bill is right, exchange them on the learner records.");
    }

    private bool HasGrant(LearnerCase learner) => learner.ProgrammeIds.Any(p => index.ActiveGrantsOf(learner.LearnerId, p).Count > 0);

    private HashSet<string> KeysOf(LearnerCase learner)
    {
        int digits = index.Records.Settings.LrnDigits.Value;
        IEnumerable<string> lrns = learner.Lines.Select(l => l.Lrn)
            .Append(learner.Learner?.Lrn)
            .Select(Number.Normal)
            .OfType<string>()
            .Where(n => Number.IsWellFormedLrn(n, digits))
            .Select(n => "lrn " + n);
        IEnumerable<string> certificates = learner.Lines
            .Where(l => Number.Normal(l.CertificateNumber) is not null)
            .Select(l => $"certificate {l.ProgrammeId} {Number.Normal(l.CertificateNumber)}");
        return [.. lrns, .. certificates];
    }

    /// <summary>One bill that asks again for what another asks for, said once and not for each learner.</summary>
    public void BillsThatRepeat()
    {
        foreach (RepeatedBills.Repeat repeat in index.Repeated.Found)
        {
            index.Corrected.AlsoOnBill(repeat.SetAside);
            foreach (VoucherBillingLine line in repeat.SetAside.Where(l => repeat.FitsTheGrants || l.Status == BillingLineStatus.Paid || l.ReceivedAmount > Centavos.Zero))
            {
                receipts.Report([(line.LearnerId, line.ProgrammeId)]);
                index.CaseOf(line.LearnerId)!.BilledTwice |= repeat.FitsTheGrants;
            }

            Centavos received = repeat.SetAside.Aggregate(Centavos.Zero, (sum, l) => sum + (l.ReceivedAmount ?? Centavos.Zero));
            string part = repeat.Lines.Select(l => l.Instalment).Distinct().ToList() is [{ } number] ? $"instalment {number}" : "the same part of the year";
            log.Add(
                VoucherCodes.BillRepeats,
                FindingSeverity.Error,
                [Ref.Billing(repeat.EarlierBill), Ref.Billing(repeat.LaterBill), .. Ref.Lines(repeat.Lines), .. repeat.Lines.Select(l => Ref.Learner(l.LearnerId))],
                $"Bill {repeat.LaterBill} asks again for what bill {repeat.EarlierBill} asks for.",
                $"Both bill {part} for {Text.Count(repeat.Learners, "learner")}. "
                + (repeat.FitsTheGrants
                    ? repeat.TooEarly is { } cutOff
                        ? $"The cut-off of the other instalment is {Text.Day(cutOff)}, and bill {repeat.LaterBill} came before it, so this may be one bill that was made twice.{receipts.OnTwoBills(repeat.EarlierBill, repeat.LaterBill, repeat.Lines)}"
                        : "The two together are no more than the grants, so one of the bills probably has the wrong instalment number."
                    : "The two together are more than the grants, so this may be one bill that was made twice."),
                repeat.TooEarly is not null
                    ? "Look at the two bills and at the programme's list of who and what each one pays for, before you change a number. A changed number would hide a bill that was made twice. If it was, cancel the lines of the second one, and ask the programme office before any money is sent back. "
                      + "Correct the number only if the programme says that the second bill is for another instalment."
                    : repeat.FitsTheGrants
                    ? $"Look at the instalment number of both bills and at the programme's list, and correct the wrong one. No money is given back for a wrong number. The other checks read bill {repeat.LaterBill} as the instalment that is missing."
                    : "Look at both bills and at what was sent to the programme. If one bill was made twice, cancel the lines of the second one."
                      + (received > Centavos.Zero ? $" Its lines say PHP {received} was received, so look at the bank record too, and ask the programme office before any money is sent back." : string.Empty));
        }
    }

    /// <summary>The rest of a grant on a new bill, or what a raise added. It is right as often as not, so it is one note.</summary>
    public void BilledInParts()
    {
        foreach (string programme in index.OpenCases.Where(c => !c.BilledTwice).SelectMany(c => c.ProgrammeIds).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            List<(LearnerCase Learner, List<VoucherBillingLine> Lines)> parts =
            [
                .. index.OpenCases.Where(c => !c.BilledTwice)
                    .Select(c => (c, c.LinesOf(programme).Where(l => c.LinesOf(programme).Any(other => other != l && index.Repeated.AreParts(l, other))).ToList()))
                    .Where(x => x.Item2.Count > 0),
            ];
            if (parts.Count == 0)
            {
                continue;
            }

            log.Add(
                VoucherCodes.BilledInParts,
                FindingSeverity.Info,
                [Ref.Programme(programme), .. parts.SelectMany(p => Ref.Lines(p.Lines).Append(Ref.Learner(p.Learner.LearnerId)))],
                $"{Text.Count(parts.Count, "learner")} {Text.Verb(parts.Count, "has", "have")} two different amounts billed for the same part of the year under {programme}.",
                $"{Text.Named("Learner", parts.Select(p => p.Learner.LearnerId))}. Together the amounts are no more than the grant.",
                "This is fine if the second amount is the rest of the grant, or what a raise added. If it is the same claim again with a wrong amount, cancel it.");
        }
    }

    public void SameLearnerTwice()
    {
        foreach (LearnerCase learner in index.OpenCases)
        {
            List<VoucherBillingLine> repeated = [];
            foreach (string programme in learner.ProgrammeIds)
            {
                List<VoucherBillingLine> kept = [];
                foreach (VoucherBillingLine line in learner.LinesOf(programme))
                {
                    List<VoucherBillingLine> same = [.. kept.Where(k => index.Repeated.AskForTheSame(k, line))];
                    if (same.Count == 0)
                    {
                        kept.Add(line);
                        continue;
                    }

                    index.Corrected.Drop([line]);
                    repeated.AddRange(same.Append(line));
                }
            }

            if (repeated.Count == 0)
            {
                continue;
            }

            learner.BilledTwice = true;
            List<DateOnly?> cutOffs = [.. repeated.Distinct().Select(index.Repeated.TooEarlyForAnother)];
            DateOnly? tooEarly = cutOffs.Contains(null) ? null : cutOffs.Max();
            Centavos paidAgain = repeated.Distinct().GroupBy(l => l.ProgrammeId).Aggregate(Centavos.Zero, (sum, g) => sum + receipts.PaidAgain(learner, g.Key, [.. g]));
            log.Add(
                VoucherCodes.SameLearnerTwice,
                FindingSeverity.Error,
                Ref.Lines(repeated).Append(Ref.Learner(learner.LearnerId)),
                $"Learner {learner.LearnerId} is billed more than once for the same part of the year.",
                $"{Text.LinesFirst(repeated)} are for the same programme and the same instalment.",
                (tooEarly is { } cutOff
                    ? $"Look at the bills the lines are on and at the programme's list first. The cut-off of the other instalment is {Text.Day(cutOff)}, so a wrong number is not likely, and changing it would hide a double claim. If the lines really bill the same part, cancel the extra one"
                    : "Look at the instalment number of each bill first, and correct it if the whole bill is for another instalment. If the lines really bill the same part, cancel the extra one")
                + (paidAgain > Centavos.Zero ? $", and once the bank record shows it was paid twice, the money for it goes back: PHP {paidAgain}." : ".")
                + " The amounts for this learner are checked after that.");
        }
    }

    public void ProbableDuplicates()
    {
        IEnumerable<List<LearnerCase>> alike = index.OpenCases
            .Where(c => !c.NeverAttended)
            .GroupBy(c => index.People[c.LearnerId].Key)
            .Where(g => g.Count() > 1)
            .SelectMany(g => Grouping.Pairwise([.. g], (a, b) => index.LooksLikeOneChild(a.LearnerId, b.LearnerId)))
            .Where(g => !g.All(c => c.SharesANumber));
        foreach (List<LearnerCase> group in alike)
        {
            foreach (LearnerCase extra in group.Skip(1))
            {
                extra.CountedElsewhere = true;
                index.Corrected.Drop(extra.Lines);
            }

            log.Add(
                VoucherCodes.ProbableDuplicate,
                FindingSeverity.Warning,
                Ref.Cases(group),
                $"{group.Count} billed learner records may be the same child.",
                $"Learners {Text.Ids(group.Select(c => c.LearnerId))} have the same name and birth date, or day and month swapped, but different numbers.",
                IfItIsOneChild(group));
        }
    }

    /// <summary>
    /// Records that are almost one child: a letter, a second first name, the surname or one part of the birth date is
    /// different. Twins, children who only share a birthday and pairs that somebody compared are not asked about.
    /// </summary>
    public void LookAlikes()
    {
        foreach ((LearnerCase a, LearnerCase b) in Birthdays.Pairs().Where(p => !p.A.CountedElsewhere && !p.B.CountedElsewhere))
        {
            AskAbout(a, b);
        }
    }

    /// <summary>One birth date filled in for many learners is one mistake, and not one for each two of them.</summary>
    public void BirthDatesFilledIn()
    {
        foreach (Birthdays.Crowd crowd in Birthdays.Crowded.Values)
        {
            int name = Math.Max(crowd.SameFirstName, crowd.SameSurname);
            log.Add(
                VoucherCodes.ManyBornOnOneDay,
                FindingSeverity.Warning,
                Ref.Cases(crowd.Learners),
                $"{crowd.Learners.Count} billed learners have the same birth date.",
                (name > Birthdays.MostOfOneName ? $"{name} of them have the same {(crowd.SameFirstName >= crowd.SameSurname ? "first name" : "surname")} too. " : string.Empty)
                + "That is more than chance gives, so the date was probably filled in for all of them.",
                "Look at how these learners were entered or brought in, and correct the birth dates from the birth certificates first. Then check again. Until then they are not compared with each other to find one child on two records.");
        }
    }

    private void AskAbout(LearnerCase a, LearnerCase b)
    {
        if ((a.SharesANumber && b.SharesANumber) || index.AreTwoChildren(a.LearnerId, b.LearnerId) || index.People[a.LearnerId].AlmostLike(index.People[b.LearnerId]) is not { } likeness)
        {
            return;
        }

        // Sex is one letter and often mistyped, but a boy and a girl with names this close are mostly brother and sister.
        bool isSameSex = a.Learner!.Sex == b.Learner!.Sex;
        if (!isSameSex && !likeness.IsStrong)
        {
            return;
        }

        log.Add(
            VoucherCodes.MaybeSameChild,
            likeness.IsStrong && isSameSex ? FindingSeverity.Warning : FindingSeverity.Info,
            Ref.Cases([a, b]),
            $"Are learners {Text.Ids([a.LearnerId, b.LearnerId])} the same child?",
            $"Both are billed, with {(isSameSex ? "the same sex" : "another sex")}{(a.Learner.BirthDate == b.Learner.BirthDate ? " and the same birth date" : string.Empty)}. {likeness.Words}",
            IfItIsOneChild([a, b]));
    }

    /// <summary>
    /// Two records that bill two parts of one year together ask for one grant. Only what both bill, or what is under two
    /// programmes, was claimed twice.
    /// </summary>
    private string IfItIsOneChild(List<LearnerCase> records)
    {
        List<VoucherBillingLine> all = [.. records.SelectMany(c => c.Lines)];
        List<VoucherBillingLine> twice = [.. all.Where(l => all.Any(o => o.LearnerId != l.LearnerId && (o.ProgrammeId != l.ProgrammeId || RepeatedBills.BillTheSamePart(o, l))))];
        const string ifTwo = ". If they are two children, write on the learner record who checked it and when, and this is not asked again.";
        if (twice.Count == 0)
        {
            return "Compare the birth certificates. If it is one child, keep one record. Each record is billed for another part of the year, so nothing was asked for too much: move the line and its payment to the record you keep, "
                + "and put the LRN and the certificate number of that record on it. Then end the other grant, and take its subsidy credit off the account with a dated entry" + ifTwo;
        }

        HashSet<string> ids = [.. twice.Select(l => l.Id)];
        List<long> kept = [.. records.Select(c => MoneyFor(c, ids))];
        Centavos again = new(kept.Sum() - kept.Max());
        return "Compare the birth certificates. If it is one child, keep one record. "
            + (twice.Count == all.Count ? "Cancel the other line" : "Cancel the other line where both bill the same part of the year, move a line for another part to the record you keep")
            + ", end the other grant, and take its subsidy credit off the account with a dated entry"
            + (again > Centavos.Zero ? $". The programme then paid PHP {again} twice, so ask the programme office how it goes back" : string.Empty)
            + ifTwo;
    }

    private long MoneyFor(LearnerCase learner, HashSet<string> among)
    {
        long money = 0;
        foreach (string programme in learner.ProgrammeIds)
        {
            IReadOnlyList<VoucherBillingLine> lines = learner.LinesOf(programme);
            List<VoucherBillingLine> own = [.. lines.Where(l => among.Contains(l.Id))];
            long kept = Math.Max(receipts.Kept(learner.LearnerId, programme, lines).Value, 0);
            money += own.Count == lines.Count ? kept
                : own.Exists(l => l.ReceivedAmount is not null) ? own.Sum(l => l.ReceivedAmount?.Value ?? 0)
                : Math.Min(kept, own.Sum(l => l.Amount.Value));
        }

        return money;
    }

    /// <summary>A birth date that no learner can have. The finding never repeats the date.</summary>
    public void BirthDates()
    {
        PolicyValue<AgeRange> ages = index.Records.Settings.LearnerAges;
        foreach (LearnerCase learner in index.OpenCases.Where(c => !Birthdays.Crowded.ContainsKey(c.Learner!.BirthDate)))
        {
            int age = index.Year.StartYear - learner.Learner!.BirthDate.Year;
            if (age >= ages.Value.Youngest && age <= ages.Value.Oldest)
            {
                continue;
            }

            log.AddByRule(
                VoucherCodes.BirthDateNotPossible,
                ages,
                "range of ages",
                [Ref.Learner(learner.LearnerId)],
                $"The birth date of learner {learner.LearnerId} cannot be right.",
                $"It would make the learner {(age < ages.Value.Youngest ? $"younger than {ages.Value.Youngest}" : $"older than {ages.Value.Oldest}")} in the year the school year starts.",
                "Compare it with the birth certificate and correct the year.",
                FindingSeverity.Warning);
        }
    }

    public void LearnerReferenceNumbers()
    {
        foreach (LearnerCase learner in index.OpenCases.Where(c => !c.SharesANumber))
        {
            CheckLrn(learner);
        }
    }

    private void CheckLrn(LearnerCase learner)
    {
        string? recorded = Number.Normal(learner.Learner!.Lrn);
        List<VoucherBillingLine> different = [.. learner.Lines.Where(l => recorded is not null && Number.Normal(l.Lrn) is { } n && n != recorded)];
        if (different.Count > 0)
        {
            log.Add(
                VoucherCodes.LrnDiffers,
                FindingSeverity.Error,
                Ref.Lines(different).Append(Ref.Learner(learner.LearnerId)),
                $"The LRN on the bill is not the LRN on record for learner {learner.LearnerId}.",
                $"{Text.LinesFirst(different)} {Text.Verb(different.Count, "carries", "carry")} {OwnerOf(learner, different)}.",
                "Check the LRN against the learner's official record and correct the wrong one.");
            return;
        }

        List<VoucherBillingLine> without = [.. learner.Lines.Where(l => Number.Normal(l.Lrn) is null)];
        if (recorded is null || without.Count > 0)
        {
            ReportMissingLrn(learner, recorded is null, without);
            return;
        }

        PolicyValue<int> digits = index.Records.Settings.LrnDigits;
        if (!Number.IsWellFormedLrn(recorded, digits.Value))
        {
            log.AddByRule(
                VoucherCodes.LrnMalformed,
                digits,
                "LRN length",
                Ref.Case(learner),
                $"The LRN of learner {learner.LearnerId} does not look like a real LRN.",
                $"An LRN is {digits.Value} digits and not one digit repeated. This one has {recorded.Length} characters.",
                "Correct it from the learner's official record before the bill goes out.");
            return;
        }

        ReportLrnOnAnotherRecord(learner, recorded);
    }

    private string OwnerOf(LearnerCase learner, List<VoucherBillingLine> lines)
    {
        List<string> owners = [.. lines.SelectMany(l => _notBilledByLrn[Number.Normal(l.Lrn)!]).Distinct().Where(id => id != learner.LearnerId)];
        return owners.Count == 0
            ? "another number, and no other learner of the school has it"
            : $"the LRN of {Text.Named("learner", owners)}, who {Text.Verb(owners.Count)} not billed";
    }

    private void ReportLrnOnAnotherRecord(LearnerCase learner, string lrn)
    {
        List<string> others = [.. _notBilledByLrn[lrn]];
        if (others.Count == 0 || learner.WithoutGrant.Count > 0)
        {
            return;
        }

        bool looksSame = others.Any(id => index.LooksLikeOneChild(id, learner.LearnerId));
        index.ExplainedGrants.UnionWith(others.SelectMany(id => learner.ProgrammeIds.SelectMany(p => index.GrantsOf(id, p))).Select(g => g.Id));
        log.Add(
            VoucherCodes.LrnOnAnotherRecord,
            FindingSeverity.Warning,
            others.Select(Ref.Learner).Concat(Ref.Case(learner)),
            $"The LRN billed for learner {learner.LearnerId} is also on another learner record.",
            $"{Text.Named("Learner", others)}, not billed, {Text.Verb(others.Count, "has", "have")} the same LRN."
            + (looksSame ? " Name and birth date also match, so this looks like one child entered twice." : string.Empty),
            "Check the LRN against each learner's official record. Correct the wrong one, or keep one record if it is one child.");
    }

    private void ReportMissingLrn(LearnerCase learner, bool notOnRecord, List<VoucherBillingLine> without)
    {
        VoucherProgramme? programme = learner.ProgrammeIds
            .Select(p => index.Programmes.GetValueOrDefault(p))
            .FirstOrDefault(p => p is not null && p.LrnRequired.IsKnown && p.LrnRequired.Value);
        if (programme is null)
        {
            return;
        }

        string where = (notOnRecord, without.Count) switch
        {
            (true, 0) => "The bill has one but the learner record does not.",
            (true, _) => "Neither the learner record nor the bill has one.",
            _ => $"The learner record has one, but {Text.Lines(without)} {Text.Verb(without.Count, "does", "do")} not.",
        };
        bool isOnRecord = !notOnRecord;
        bool isSent = without.Any(l => l.Status != BillingLineStatus.Draft);
        string action = !isOnRecord
            ? "Get the LRN from the learner's official record and enter it in both places."
            : "Copy the LRN from the learner record to the line." + (isSent ? " Tell the programme office too, because the bill was sent without it." : string.Empty);
        log.AddByRule(
            VoucherCodes.LrnMissing,
            programme.LrnRequired,
            "rule that an LRN is needed",
            Ref.Case(learner),
            $"Learner {learner.LearnerId} is billed without a complete LRN.",
            where,
            action);
    }
}

internal static class Grouping
{
    /// <summary>Groups of two or more items linked through any shared key.</summary>
    public static IEnumerable<List<T>> Connected<T>(IReadOnlyList<T> items, Func<T, IEnumerable<string>> keys)
        where T : class
    {
        Dictionary<string, List<T>> byKey = items
            .SelectMany(item => keys(item).Select(key => (key, item)))
            .GroupBy(x => x.key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.item).ToList(), StringComparer.Ordinal);
        return Walk(items, item => keys(item).SelectMany(key => byKey[key]));
    }

    public static IEnumerable<List<T>> Pairwise<T>(IReadOnlyList<T> items, Func<T, T, bool> linked)
        where T : class =>
        Walk(items, item => items.Where(other => other != item && linked(item, other)));

    private static IEnumerable<List<T>> Walk<T>(IReadOnlyList<T> items, Func<T, IEnumerable<T>> neighbours)
        where T : class
    {
        HashSet<T> seen = [];
        foreach (T start in items)
        {
            if (!seen.Add(start))
            {
                continue;
            }

            HashSet<T> group = [start];
            Queue<T> queue = new(group);
            while (queue.TryDequeue(out T? item))
            {
                foreach (T next in neighbours(item).Where(seen.Add))
                {
                    group.Add(next);
                    queue.Enqueue(next);
                }
            }

            if (group.Count > 1)
            {
                yield return [.. items.Where(group.Contains)];
            }
        }
    }
}
