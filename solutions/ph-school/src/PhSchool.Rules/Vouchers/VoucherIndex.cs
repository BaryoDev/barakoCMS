using PhSchool.Rules.Model;

namespace PhSchool.Rules.Vouchers;

/// <summary>The records arranged for lookup, always in id order so that input order never changes an answer.</summary>
internal sealed class VoucherIndex
{
    private readonly ILookup<string, Enrolment> _enrolments;
    private readonly ILookup<(string Learner, string Programme), VoucherGrant> _grants;
    private readonly ILookup<(string Learner, string Programme), VoucherBillingLine> _linesOf;
    private readonly ILookup<string, string> _programmesBilled;
    private readonly Dictionary<string, LearnerCase> _caseOf;
    private readonly HashSet<DateOnly> _cutOffs;
    private readonly ILookup<string, LearnerCase> _casesByPerson;
    private readonly HashSet<(string, string)> _twoChildren;

    public VoucherIndex(VoucherRecords records)
    {
        records = ProgrammeSpelling.Settle(records);
        Records = records;
        RefuseSharedIds(records.Learners.Select(l => l.Id), "learner");
        RefuseSharedIds(records.BillingLines.Select(l => l.Id), "billing line");
        RefuseSharedIds(records.Grants.Select(g => g.Id), "grant");
        RefuseSharedIds(records.Enrolments.Select(e => e.Id), "enrolment");

        Programmes = records.Programmes
            .Where(p => p.SchoolYear == records.SchoolYear)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        _cutOffs = [.. Programmes.Values.Where(p => p.CutOffs.IsKnown).SelectMany(p => p.CutOffs.Value).Select(c => c.On).Distinct()];
        Learners = records.Learners.ToDictionary(l => l.Id, StringComparer.Ordinal);
        People = records.Learners.ToDictionary(l => l.Id, PersonKey.Of, StringComparer.Ordinal);
        _twoChildren = [.. records.CheckedPairs.SelectMany(p => new[] { (p.LearnerId, p.OtherLearnerId), (p.OtherLearnerId, p.LearnerId) })];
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
        BillYears = new BillYears(records, AllLiveLines);
        Repeated = new RepeatedBills(
            this,
            [
                .. AllLiveLines.Where(l => l.SchoolYear == Year)
                    .Concat(BillYears.Adopted.Select(l => l with { SchoolYear = Year }))
                    .OrderBy(l => l.Id, StringComparer.Ordinal),
            ]);
        LiveLines = Repeated.Lines;
        _linesOf = LiveLines.ToLookup(l => (l.LearnerId, l.ProgrammeId));
        _programmesBilled = LiveLines.ToLookup(l => l.LearnerId, l => l.ProgrammeId, StringComparer.Ordinal);
        Cases =
        [
            .. LiveLines
                .Where(l => !BeganLater(l))
                .GroupBy(l => l.LearnerId, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new LearnerCase(g.Key, Learners.GetValueOrDefault(g.Key), [.. g], EnrolmentsOf(g.Key))),
        ];
        _caseOf = Cases.ToDictionary(c => c.LearnerId, StringComparer.Ordinal);
        _casesByPerson = Cases.Where(c => c.Learner is not null).ToLookup(c => People[c.LearnerId].Key, StringComparer.Ordinal);
    }

    public VoucherRecords Records { get; }

    public SchoolYear Year => Records.SchoolYear;

    public IReadOnlyDictionary<string, VoucherProgramme> Programmes { get; }

    public IReadOnlyDictionary<string, Learner> Learners { get; }

    public IReadOnlyDictionary<string, PersonKey> People { get; }

    public BillYears BillYears { get; }

    public RepeatedBills Repeated { get; }

    public IReadOnlyList<VoucherGrant> Grants { get; }

    public IReadOnlyList<VoucherBillingLine> AllLiveLines { get; }

    public IReadOnlyList<VoucherBillingLine> LiveLines { get; }

    public IReadOnlyList<LearnerCase> Cases { get; }

    public IEnumerable<LearnerCase> OpenCases => Cases.Where(c => !c.Blocked);

    /// <summary>Unbilled grants that a reported finding already accounts for.</summary>
    public HashSet<string> ExplainedGrants { get; } = new(StringComparer.Ordinal);

    public BillingCorrections Corrected { get; } = new();

    public LearnerCase? CaseOf(string learnerId) => _caseOf.GetValueOrDefault(learnerId);

    public bool IsBilled(string learnerId, string programmeId) => _linesOf[(learnerId, programmeId)].Any();

    public IEnumerable<string> ProgrammesBilledFor(string learnerId) => _programmesBilled[learnerId];

    /// <summary>Other billed learners who may be the same child, or nobody when so many share the name and birth date that it says nothing.</summary>
    public IEnumerable<LearnerCase> BilledLookAlikes(string learnerId) =>
        _casesByPerson[People[learnerId].Key] is var same && same.Count() > Birthdays.MostOfOneName
            ? []
            : same.Where(c => c.LearnerId != learnerId && LooksLikeOneChild(c.LearnerId, learnerId));

    /// <summary>Somebody compared the two and wrote down that they are two children.</summary>
    public bool AreTwoChildren(string learner, string other) => _twoChildren.Contains((learner, other));

    public bool LooksLikeOneChild(string learner, string other) => People[learner].LooksLike(People[other]) && !AreTwoChildren(learner, other);

    public string? WellFormedLrn(string learnerId) =>
        Learners.TryGetValue(learnerId, out Learner? learner)
        && Number.Normal(learner.Lrn) is { } lrn
        && Number.IsWellFormedLrn(lrn, Records.Settings.LrnDigits.Value)
            ? lrn
            : null;

    /// <summary>The programme that is known to rule the other out, an official rule first.</summary>
    public VoucherProgramme? Excluding(string first, string second) =>
        new[] { (first, second), (second, first) }
            .Where(pair => Programmes.TryGetValue(pair.Item1, out VoucherProgramme? p)
                && pair.Item1 != pair.Item2
                && p.MayNotCombineWith.IsKnown
                && p.MayNotCombineWith.Value.Any(other => ProgrammeSpelling.Same(other, pair.Item2)))
            .Select(pair => Programmes[pair.Item1])
            .OrderBy(p => p.MayNotCombineWith.MaySupportAnError ? 0 : 1)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    public IReadOnlyList<Enrolment> EnrolmentsOf(string learnerId) => EnrolmentsOf(learnerId, Year);

    /// <summary>
    /// The enrolments that took effect. A cancelled one is among them while nothing replaced it, because the
    /// learner was here until it was cancelled.
    /// </summary>
    public IReadOnlyList<Enrolment> EnrolmentsOf(string learnerId, SchoolYear year)
    {
        List<Enrolment> all = [.. _enrolments[learnerId].Where(e => e.SchoolYear == year && TookEffect(e))];
        List<Enrolment> standing = [.. all.Where(e => e.Status != EnrolmentStatus.Cancelled)];
        return standing.Count == 0 || standing.Count == all.Count
            ? all
            : [.. all.Where(e => standing.Contains(e) || (year == Year && _cutOffs.Any(d => Covers(e, d) && !standing.Any(s => Covers(s, d)))))];
    }

    public IReadOnlyList<Enrolment> ApplicationsOf(string learnerId) =>
        [.. _enrolments[learnerId].Where(e => e.SchoolYear == Year && !TookEffect(e))];

    public IReadOnlyList<VoucherGrant> GrantsOf(string learnerId, string programmeId) => [.. _grants[(learnerId, programmeId)]];

    public IReadOnlyList<VoucherGrant> ActiveGrantsOf(string learnerId, string programmeId) =>
        [.. GrantsOf(learnerId, programmeId).Where(g => g.Status == GrantStatus.Active)];

    /// <summary>The grant a claim is measured against: an active one first, then the one the bill names or agrees with.</summary>
    public VoucherGrant? GrantFor(LearnerCase learner, string programmeId)
    {
        long billed = learner.LinesOf(programmeId).Sum(l => l.Amount.Value);
        HashSet<string> named = [.. learner.LinesOf(programmeId).Select(l => Number.Normal(l.CertificateNumber)).OfType<string>()];
        return GrantsOf(learner.LearnerId, programmeId)
            .Where(g => g.Status != GrantStatus.Pending)
            .OrderBy(g => g.Status == GrantStatus.Active ? 0 : 1)
            .ThenBy(g => Number.Normal(g.CertificateNumber) is { } number && named.Contains(number) ? 0 : 1)
            .ThenBy(g => g.Amount.Value == billed ? 0 : 1)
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

    /// <summary>From the table of the year being checked, or else the latest table that knows it.</summary>
    public PolicyValue<SchoolYear>? StartOf(string programmeId) =>
        Records.Programmes
            .Where(p => p.Id == programmeId && p.FirstSchoolYear.IsKnown)
            .OrderBy(p => p.SchoolYear == Year ? 0 : 1)
            .ThenByDescending(p => p.SchoolYear.StartYear)
            .FirstOrDefault()?.FirstSchoolYear;

    public bool BeganLater(VoucherBillingLine line) =>
        StartOf(line.ProgrammeId) is { } start && line.SchoolYear.StartYear < start.Value.StartYear;

    public static bool HasLeft(Enrolment enrolment) =>
        enrolment.LeftOn is not null || enrolment.Status is EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped or EnrolmentStatus.Cancelled;

    /// <summary>The learner left and nobody wrote down when, so this enrolment has no known end.</summary>
    public static bool HasNoKnownEnd(Enrolment enrolment) => HasLeft(enrolment) && enrolment.LeftOn is null;

    public static bool Covers(Enrolment enrolment, DateOnly date) =>
        (enrolment.EnrolledOn is null || enrolment.EnrolledOn <= date) && (enrolment.LeftOn is null || enrolment.LeftOn >= date);

    /// <summary>A cancelled enrolment with an enrolment date was one until that day. Without the date only an application was cancelled.</summary>
    public static bool TookEffect(Enrolment enrolment) => enrolment.Status switch
    {
        EnrolmentStatus.Enrolled or EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped or EnrolmentStatus.Completed => true,
        EnrolmentStatus.Cancelled => enrolment.EnrolledOn is not null,
        _ => false,
    };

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
