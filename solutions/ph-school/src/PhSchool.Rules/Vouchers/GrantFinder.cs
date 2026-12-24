namespace PhSchool.Rules.Vouchers;

/// <summary>
/// When a line has no grant behind it, the grant is often there under another learner or programme. Naming it
/// turns two findings, one of them misleading, into one that says what to do.
/// </summary>
internal sealed class GrantFinder(VoucherIndex index)
{
    public string Hint(LearnerCase learner)
    {
        HashSet<string> certificates = [.. learner.Lines.Select(l => Number.Normal(l.CertificateNumber)).OfType<string>()];
        List<VoucherGrant> found = [.. index.Grants.Where(g => IsUnbilled(g) && IsMeantFor(g, learner, certificates))];
        index.ExplainedGrants.UnionWith(found.Select(g => g.Id));
        return found.Count == 0
            ? string.Empty
            : $" Grant(s) {Text.Ids(found.Select(g => g.Id))} of learner(s) {Text.Ids(found.Select(g => g.LearnerId))} match it and are not billed.";
    }

    private bool IsUnbilled(VoucherGrant grant) =>
        grant.Status == GrantStatus.Active
        && !index.LiveLines.Any(l => l.LearnerId == grant.LearnerId && l.ProgrammeId == grant.ProgrammeId);

    private bool IsMeantFor(VoucherGrant grant, LearnerCase learner, HashSet<string> certificates) =>
        grant.LearnerId == learner.LearnerId
        || (Number.Normal(grant.CertificateNumber) is { } number && certificates.Contains(number))
        || (index.Learners.TryGetValue(grant.LearnerId, out Model.Learner? other) && SamePerson.Looks(other, learner.Learner));
}
