namespace PhSchool.Rules.Vouchers;

/// <summary>
/// When a line has no grant behind it, the grant is often there under another learner or programme. Naming it
/// turns two findings, one of them misleading, into one that says what to do.
/// </summary>
internal sealed class GrantFinder
{
    private readonly VoucherIndex _index;
    private readonly ILookup<string, VoucherGrant> _byLearner;
    private readonly ILookup<string, VoucherGrant> _byCertificate;
    private readonly ILookup<string, VoucherGrant> _byPerson;
    private readonly ILookup<string, VoucherGrant> _byLrn;

    public GrantFinder(VoucherIndex index)
    {
        _index = index;
        List<VoucherGrant> unbilled = [.. index.Grants.Where(g => g.Status == GrantStatus.Active && !index.IsBilled(g.LearnerId, g.ProgrammeId))];
        List<VoucherGrant> known = [.. unbilled.Where(g => index.Learners.ContainsKey(g.LearnerId))];
        _byLearner = unbilled.ToLookup(g => g.LearnerId, StringComparer.Ordinal);
        _byCertificate = unbilled
            .Where(g => Number.Normal(g.CertificateNumber) is not null)
            .ToLookup(g => Number.Normal(g.CertificateNumber)!, StringComparer.Ordinal);
        _byPerson = known.ToLookup(g => index.People[g.LearnerId].Key, StringComparer.Ordinal);
        _byLrn = known
            .Where(g => index.WellFormedLrn(g.LearnerId) is not null)
            .ToLookup(g => index.WellFormedLrn(g.LearnerId)!, StringComparer.Ordinal);
    }

    /// <summary>A number or a person that so many grants share was filled in for all of them, and points at none.</summary>
    private static IEnumerable<VoucherGrant> Few(IEnumerable<VoucherGrant> grants) => grants.Count() > Birthdays.MostOfOneName ? [] : grants;

    public string Hint(LearnerCase learner) => Hint(Matching(learner));

    public static string Hint(IReadOnlyList<VoucherGrant> found) => found.Count == 0
        ? string.Empty
        : $" {Text.Named("Grant", found.Select(g => g.Id))} of {Text.Named("learner", found.Select(g => g.LearnerId))} {Text.Verb(found.Count, "matches it and is", "match it and are")} not billed.";

    /// <summary>Grants that nobody billed and that are probably the one behind these lines.</summary>
    public IReadOnlyList<VoucherGrant> Matching(LearnerCase learner)
    {
        IEnumerable<VoucherGrant> candidates = _byLearner[learner.LearnerId]
            .Concat(learner.Lines.Select(l => Number.Normal(l.CertificateNumber)).OfType<string>().Distinct().SelectMany(n => Few(_byCertificate[n])));
        if (_index.People.TryGetValue(learner.LearnerId, out PersonKey? person))
        {
            candidates = candidates
                .Concat(Few(_byPerson[person.Key]).Where(g => _index.LooksLikeOneChild(g.LearnerId, learner.LearnerId)))
                .Concat(_index.WellFormedLrn(learner.LearnerId) is { } lrn ? Few(_byLrn[lrn]) : []);
        }

        List<VoucherGrant> found = [.. candidates.Distinct()];
        _index.ExplainedGrants.UnionWith(found.Select(g => g.Id));
        return found;
    }
}
