namespace PhSchool.Rules.Ledger;

/// <summary>One line of the cashier's, bank's or remittance list.</summary>
public sealed record Collection(string? Reference, DateOnly Date, Centavos Amount);

/// <summary>Everything both sides hold under one reference number.</summary>
public sealed record ReferenceComparison(
    string Reference,
    IReadOnlyList<LedgerEntry> Payments,
    IReadOnlyList<Collection> Collections)
{
    public Centavos LedgerTotal => Payments.Aggregate(Centavos.Zero, (sum, payment) => sum + payment.Amount);

    public Centavos CollectionTotal => Collections.Aggregate(Centavos.Zero, (sum, collection) => sum + collection.Amount);

    public Centavos Difference => LedgerTotal - CollectionTotal;

    /// <summary>One sum of money posted to several learners, one payment each, that adds up to what came in.</summary>
    public bool IsSharedByLearners =>
        Payments.Count > 1
        && Payments.DistinctBy(payment => payment.LearnerId).Count() == Payments.Count
        && Collections.Count > 0
        && Difference == Centavos.Zero;
}

/// <summary>
/// The payments of a ledger against the collection list. One reference can appear in more than one list,
/// for example as a duplicate whose totals also differ. A reference that several learners share is a
/// duplicate only when the total does not agree or a learner has it twice.
/// </summary>
public sealed record ReconciliationReport(
    Centavos LedgerTotal,
    Centavos CollectionTotal,
    IReadOnlyList<ReferenceComparison> MissingFromCollections,
    IReadOnlyList<ReferenceComparison> MissingFromLedger,
    IReadOnlyList<ReferenceComparison> DuplicatesInLedger,
    IReadOnlyList<ReferenceComparison> DuplicatesInCollections,
    IReadOnlyList<ReferenceComparison> AmountDifferences,
    IReadOnlyList<ReferenceComparison> DateDifferences)
{
    public Centavos Difference => LedgerTotal - CollectionTotal;

    public bool Agrees =>
        MissingFromCollections.Count + MissingFromLedger.Count + DuplicatesInLedger.Count
        + DuplicatesInCollections.Count + AmountDifferences.Count + DateDifferences.Count == 0;
}

public static class Reconciliation
{
    /// <summary>
    /// Compares payments that are not voided with the collections, by reference number. Totals under one
    /// reference are compared, so one remittance that pays many learners agrees when the sums agree.
    /// Pass the whole ledger so that voids and the entries they cancel arrive together.
    /// </summary>
    public static LedgerResult<ReconciliationReport> Compare(
        IEnumerable<LedgerEntry> entries,
        IReadOnlyList<Collection> collections)
    {
        List<LedgerEntry> all = [.. entries];
        IReadOnlyList<LedgerProblem> problems = LedgerCheck.Check(all);
        if (problems.Any(problem => problem.Blocks))
        {
            return new LedgerResult<ReconciliationReport>(null, problems);
        }

        if (!LedgerLimits.CanAddUp(collections.Select(collection => collection.Amount)))
        {
            var tooLarge = new LedgerProblem(LedgerCodes.AmountTooLarge, true, "The collections add up to more than the system can hold.");
            return new LedgerResult<ReconciliationReport>(null, [.. problems, tooLarge]);
        }

        List<LedgerEntry> payments = [.. Statements.LiveEntries(all).Where(entry => entry.Kind == LedgerEntryKind.Payment)];
        List<ReferenceComparison> references = Pair(payments, collections);
        List<ReferenceComparison> matched = [.. references.Where(item => item.Payments.Count > 0 && item.Collections.Count > 0)];

        var report = new ReconciliationReport(
            references.Aggregate(Centavos.Zero, (sum, item) => sum + item.LedgerTotal),
            references.Aggregate(Centavos.Zero, (sum, item) => sum + item.CollectionTotal),
            [.. references.Where(item => item.Collections.Count == 0)],
            [.. references.Where(item => item.Payments.Count == 0)],
            [.. references.Where(item => item.Payments.Count > 1 && !item.IsSharedByLearners)],
            [.. references.Where(item => item.Collections.Count > 1)],
            [.. matched.Where(item => item.Difference != Centavos.Zero)],
            [.. matched.Where(DatesDiffer)]);
        return new LedgerResult<ReconciliationReport>(report, problems);
    }

    private static List<ReferenceComparison> Pair(List<LedgerEntry> payments, IReadOnlyList<Collection> collections)
    {
        ILookup<string, LedgerEntry> paid = payments.ToLookup(payment => References.Normalise(payment.Reference));
        ILookup<string, Collection> collected = collections
            .Where(collection => !string.IsNullOrWhiteSpace(collection.Reference))
            .ToLookup(collection => References.Normalise(collection.Reference!));

        IEnumerable<ReferenceComparison> withReference = paid.Select(group => group.Key)
            .Union(collected.Select(group => group.Key))
            .Order(StringComparer.Ordinal)
            .Select(reference => new ReferenceComparison(reference, [.. paid[reference]], [.. collected[reference]]));
        IEnumerable<ReferenceComparison> withoutReference = collections
            .Where(collection => string.IsNullOrWhiteSpace(collection.Reference))
            .Select(collection => new ReferenceComparison(string.Empty, [], [collection]));
        return [.. withReference, .. withoutReference];
    }

    private static bool DatesDiffer(ReferenceComparison item) =>
        !item.Payments.Select(payment => payment.Date).ToHashSet().SetEquals(item.Collections.Select(collection => collection.Date));
}
