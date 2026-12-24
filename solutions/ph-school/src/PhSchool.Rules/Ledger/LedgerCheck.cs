using PhSchool.Rules.Model;

namespace PhSchool.Rules.Ledger;

/// <summary>Checks an append-only list of entries in the order they were posted.</summary>
public static class LedgerCheck
{
    /// <summary>
    /// The flags for a reference used twice come last and look only at entries that still count, so a
    /// payment voided and posted again under one receipt number is not flagged.
    /// </summary>
    public static IReadOnlyList<LedgerProblem> Check(IEnumerable<LedgerEntry> entries)
    {
        var walk = new Walk();
        var problems = new List<LedgerProblem>();
        List<LedgerEntry> all = [.. entries];
        foreach (LedgerEntry entry in all)
        {
            problems.AddRange(walk.Next(entry));
        }

        var references = new ReferenceBook();
        problems.AddRange(all.Where(walk.StillCounts).Select(references.Add).OfType<LedgerProblem>());
        return problems;
    }

    /// <summary>The problems <paramref name="candidate"/> would add if it were posted after <paramref name="existing"/>.</summary>
    public static IReadOnlyList<LedgerProblem> CheckAppend(IEnumerable<LedgerEntry> existing, LedgerEntry candidate)
    {
        var walk = new Walk();
        List<LedgerEntry> all = [.. existing];
        foreach (LedgerEntry entry in all)
        {
            walk.Next(entry);
        }

        List<LedgerProblem> problems = walk.Next(candidate);
        var references = new ReferenceBook();
        foreach (LedgerEntry entry in all.Where(walk.StillCounts))
        {
            references.Add(entry);
        }

        if (references.Add(candidate) is LedgerProblem reuse)
        {
            problems.Add(reuse);
        }

        return problems;
    }

    private sealed class Walk
    {
        private readonly Dictionary<string, LedgerEntry> _byId = new(StringComparer.Ordinal);
        private readonly HashSet<string> _voided = new(StringComparer.Ordinal);
        private decimal _total;

        public bool StillCounts(LedgerEntry entry) => !_voided.Contains(entry.Id);

        public List<LedgerProblem> Next(LedgerEntry entry)
        {
            var problems = new List<LedgerProblem>();
            void Refuse(string code, string message) => problems.Add(new LedgerProblem(code, true, message, entry.Id));

            CheckIdentity(entry, Refuse);
            CheckSubsidyCode(entry, Refuse);
            if (entry.Kind == LedgerEntryKind.Void)
            {
                CheckVoid(entry, Refuse);
            }
            else if (entry.VoidsEntryId is not null)
            {
                Refuse(LedgerCodes.VoidTargetNotAllowed, "Only a void can name an entry to cancel.");
            }

            _total += Math.Abs((decimal)entry.Amount.Value);
            if (_total > LedgerLimits.MostCentavos)
            {
                Refuse(LedgerCodes.AmountTooLarge, "The amounts in this ledger add up to more than the system can hold.");
            }

            if (!string.IsNullOrWhiteSpace(entry.Id))
            {
                _byId.TryAdd(entry.Id, entry);
            }

            return problems;
        }

        private void CheckIdentity(LedgerEntry entry, Action<string, string> refuse)
        {
            if (string.IsNullOrWhiteSpace(entry.Id))
            {
                refuse(LedgerCodes.IdMissing, "The entry has no id.");
            }
            else if (_byId.ContainsKey(entry.Id))
            {
                refuse(LedgerCodes.IdDuplicate, "Another entry already has this id.");
            }

            if (string.IsNullOrWhiteSpace(entry.LearnerId))
            {
                refuse(LedgerCodes.LearnerMissing, "The entry does not say whose account it belongs to.");
            }

            if (string.IsNullOrWhiteSpace(entry.Reference))
            {
                refuse(LedgerCodes.ReferenceMissing, "The entry has no reference number.");
            }

            if (!Enum.IsDefined(entry.Kind))
            {
                refuse(LedgerCodes.KindUnknown, "The kind of entry is not known.");
            }

            if (entry.Amount <= Centavos.Zero)
            {
                refuse(LedgerCodes.AmountNotPositive, "The amount must be more than zero. The kind of entry decides whether it adds or subtracts.");
            }
        }

        private static void CheckSubsidyCode(LedgerEntry entry, Action<string, string> refuse)
        {
            if (entry.Kind == LedgerEntryKind.SubsidyCredit && string.IsNullOrWhiteSpace(entry.SubsidyCode))
            {
                refuse(LedgerCodes.SubsidyCodeMissing, "A subsidy credit must name the program that pays it.");
            }
            else if (entry.Kind is LedgerEntryKind.Charge or LedgerEntryKind.Discount && entry.SubsidyCode is not null)
            {
                refuse(LedgerCodes.SubsidyCodeNotAllowed, "A charge or a discount cannot belong to a subsidy program.");
            }
            else if (entry.SubsidyCode is not null && string.IsNullOrWhiteSpace(entry.SubsidyCode))
            {
                refuse(LedgerCodes.SubsidyCodeMissing, "The subsidy program is blank. Leave it out for the family's own money.");
            }
        }

        private void CheckVoid(LedgerEntry entry, Action<string, string> refuse)
        {
            if (string.IsNullOrWhiteSpace(entry.Reason))
            {
                refuse(LedgerCodes.VoidReasonMissing, "A void needs a reason.");
            }

            if (entry.VoidsEntryId is null || !_byId.TryGetValue(entry.VoidsEntryId, out LedgerEntry? target))
            {
                refuse(LedgerCodes.VoidTargetMissing, "The entry to void is not in the ledger.");
                return;
            }

            if (target.Kind == LedgerEntryKind.Void)
            {
                refuse(LedgerCodes.VoidOfVoid, "A void cannot be voided. Post the entry again instead.");
                return;
            }

            if (!_voided.Add(target.Id))
            {
                refuse(LedgerCodes.VoidTwice, "The entry is already voided.");
                return;
            }

            if (target.LearnerId != entry.LearnerId || target.SchoolYear != entry.SchoolYear)
            {
                refuse(LedgerCodes.VoidAccountMismatch, "The void and the entry it cancels are on different accounts or school years.");
            }

            if (target.Amount != entry.Amount)
            {
                refuse(LedgerCodes.VoidAmountMismatch, "A void cancels the whole entry, so the amounts must be the same.");
            }

            if (entry.Date < target.Date)
            {
                refuse(LedgerCodes.VoidBeforeTarget, "The void is dated before the entry it cancels.");
            }
        }
    }

    private sealed class ReferenceBook
    {
        private readonly Dictionary<(LedgerEntryKind Kind, string Reference), ReferenceUse> _uses = [];

        /// <summary>A flag when an entry of the same kind already has the reference.</summary>
        public LedgerProblem? Add(LedgerEntry entry)
        {
            if (string.IsNullOrWhiteSpace(entry.Reference))
            {
                return null;
            }

            (LedgerEntryKind, string) key = (entry.Kind, References.Normalise(entry.Reference));
            bool fromSubsidy = entry.SubsidyCode is not null;
            if (!_uses.TryGetValue(key, out ReferenceUse? use))
            {
                _uses[key] = new ReferenceUse { AllFromSubsidy = fromSubsidy, Learners = { entry.LearnerId } };
                return null;
            }

            use.AllFromSubsidy &= fromSubsidy;
            bool newLearner = use.Learners.Add(entry.LearnerId);
            return use.AllFromSubsidy && newLearner
                ? new LedgerProblem(
                    LedgerCodes.ReferenceSharedBySubsidy,
                    false,
                    "This subsidy reference is used for more than one learner. That is normal for one remittance that covers many.",
                    entry.Id)
                : new LedgerProblem(
                    LedgerCodes.ReferenceDuplicate,
                    false,
                    "Another entry of the same kind already has this reference number.",
                    entry.Id);
        }
    }

    private sealed class ReferenceUse
    {
        public bool AllFromSubsidy { get; set; }

        public HashSet<string> Learners { get; } = new(StringComparer.Ordinal);
    }
}

internal static class References
{
    public static string Normalise(string reference) => reference.Trim().ToUpperInvariant();
}
