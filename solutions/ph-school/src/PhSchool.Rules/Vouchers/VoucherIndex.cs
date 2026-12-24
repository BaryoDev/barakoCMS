using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>The records arranged for lookup, always in id order so that input order never changes an answer.</summary>
internal sealed class VoucherIndex
{
    private readonly ILookup<string, Enrolment> _enrolments;
    private readonly ILookup<(string Learner, string Programme), VoucherGrant> _grants;

    public VoucherIndex(VoucherRecords records)
    {
        Records = records;
        RefuseSharedIds(records.Learners.Select(l => l.Id), "learner");
        RefuseSharedIds(records.BillingLines.Select(l => l.Id), "billing line");
        RefuseSharedIds(records.Grants.Select(g => g.Id), "grant");
        RefuseSharedIds(records.Enrolments.Select(e => e.Id), "enrolment");

        Programmes = records.Programmes
            .Where(p => p.SchoolYear == records.SchoolYear)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        Learners = records.Learners.ToDictionary(l => l.Id, StringComparer.Ordinal);
        _enrolments = records.Enrolments
            .OrderBy(e => e.EnrolledOn)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToLookup(e => e.LearnerId, StringComparer.Ordinal);
        Grants = [.. records.Grants.Where(g => g.SchoolYear == records.SchoolYear).OrderBy(g => g.Id, StringComparer.Ordinal)];
        _grants = Grants.ToLookup(g => (g.LearnerId, g.ProgrammeId));
        AllLiveLines =
        [
            .. records.BillingLines
                .Where(l => l.Status != BillingLineStatus.Cancelled)
                .OrderBy(l => l.Id, StringComparer.Ordinal),
        ];
        LiveLines = [.. AllLiveLines.Where(l => l.SchoolYear == records.SchoolYear)];
        Cases =
        [
            .. LiveLines
                .Where(l => !BeganLater(l))
                .GroupBy(l => l.LearnerId, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new LearnerCase(g.Key, Learners.GetValueOrDefault(g.Key), [.. g], EnrolmentsOf(g.Key))),
        ];
    }

    public VoucherRecords Records { get; }

    public SchoolYear Year => Records.SchoolYear;

    public IReadOnlyDictionary<string, VoucherProgramme> Programmes { get; }

    public IReadOnlyDictionary<string, Learner> Learners { get; }

    public IReadOnlyList<VoucherGrant> Grants { get; }

    public IReadOnlyList<VoucherBillingLine> AllLiveLines { get; }

    public IReadOnlyList<VoucherBillingLine> LiveLines { get; }

    public IReadOnlyList<LearnerCase> Cases { get; }

    public IEnumerable<LearnerCase> OpenCases => Cases.Where(c => !c.Blocked);

    /// <summary>Unbilled grants that a reported finding already accounts for.</summary>
    public HashSet<string> ExplainedGrants { get; } = new(StringComparer.Ordinal);

    public BillingCorrections Corrected { get; } = new();

    public IReadOnlyList<Enrolment> EnrolmentsOf(string learnerId) => EnrolmentsOf(learnerId, Year);

    public IReadOnlyList<Enrolment> EnrolmentsOf(string learnerId, SchoolYear year) =>
        [.. _enrolments[learnerId].Where(e => e.SchoolYear == year && TookEffect(e.Status))];

    public IReadOnlyList<Enrolment> ApplicationsOf(string learnerId) =>
        [.. _enrolments[learnerId].Where(e => e.SchoolYear == Year && !TookEffect(e.Status))];

    public IReadOnlyList<VoucherGrant> GrantsOf(string learnerId, string programmeId) => [.. _grants[(learnerId, programmeId)]];

    public IReadOnlyList<VoucherGrant> ActiveGrantsOf(string learnerId, string programmeId) =>
        [.. GrantsOf(learnerId, programmeId).Where(g => g.Status == GrantStatus.Active)];

    /// <summary>The grant a claim is measured against: an active one first, then the one the bill names.</summary>
    public VoucherGrant? GrantFor(LearnerCase learner, string programmeId)
    {
        HashSet<string> named = [.. learner.LinesOf(programmeId).Select(l => Number.Normal(l.CertificateNumber)).OfType<string>()];
        return GrantsOf(learner.LearnerId, programmeId)
            .Where(g => g.Status != GrantStatus.Pending)
            .OrderBy(g => g.Status == GrantStatus.Active ? 0 : 1)
            .ThenBy(g => Number.Normal(g.CertificateNumber) is { } number && named.Contains(number) ? 0 : 1)
            .FirstOrDefault();
    }

    public DateOnly? CutOffFor(VoucherBillingLine line)
    {
        if (!Programmes.TryGetValue(line.ProgrammeId, out VoucherProgramme? programme) || !programme.CutOffs.IsKnown)
        {
            return null;
        }

        return (programme.CutOffs.Value.FirstOrDefault(c => c.Instalment == line.Instalment)
            ?? programme.CutOffs.Value.FirstOrDefault(c => c.Instalment is null))?.On;
    }

    public PolicyValue<SchoolYear>? StartOf(string programmeId) =>
        Records.Programmes.FirstOrDefault(p => p.Id == programmeId && p.FirstSchoolYear.IsKnown)?.FirstSchoolYear;

    public bool BeganLater(VoucherBillingLine line) =>
        StartOf(line.ProgrammeId) is { } start && line.SchoolYear.StartYear < start.Value.StartYear;

    public static bool HasLeft(Enrolment enrolment) =>
        enrolment.LeftOn is not null || enrolment.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped;

    public static bool Covers(Enrolment enrolment, DateOnly date) =>
        (enrolment.EnrolledOn is null || enrolment.EnrolledOn <= date) && (enrolment.LeftOn is null || enrolment.LeftOn >= date);

    private static bool TookEffect(EnrolmentStatus status) =>
        status is EnrolmentStatus.Enrolled or EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped or EnrolmentStatus.Completed;

    private static void RefuseSharedIds(IEnumerable<string> ids, string kind)
    {
        string? shared = ids.GroupBy(id => id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1)?.Key;
        if (shared is not null)
        {
            throw new ArgumentException($"Two {kind} records have the id {shared}.", "records");
        }
    }
}

/// <summary>LRN and certificate numbers as typed by different people.</summary>
internal static class Number
{
    public static string? Normal(string? typed)
    {
        string normal = string.Concat((typed ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-')).ToUpperInvariant();
        return normal.Length == 0 ? null : normal;
    }

    /// <summary>The right length, digits only, and not a filler such as twelve zeros.</summary>
    public static bool IsWellFormedLrn(string normal, int digits) =>
        normal.Length == digits && normal.All(char.IsAsciiDigit) && normal.Distinct().Skip(1).Any();
}
