using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Ledger;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Loading;

/// <summary>One posted entry with its place in the learner's ledger.</summary>
internal sealed record PostedEntry(int Sequence, Guid Enrolment, LedgerEntry Entry);

/// <summary>
/// Loads the entries of one school. A load that finds more than its bound is an error, never a
/// shorter answer.
/// </summary>
/// <remarks>A hook passes the session of its write, so it sees what the same transaction wrote before.</remarks>
internal sealed class SchoolEntries(IQuerySession session)
{
    // Far above anything real. They keep one request from loading without end.
    public const int MostInASection = 500;
    public const int MostPerLearner = 50;
    private const int MostLedgerEntries = 2000;
    private const int MostRequirements = 200;

    /// <summary>The entries of a type whose reference field holds an id.</summary>
    public async Task<IReadOnlyList<Content>> PointingAtAsync(string type, string field, Guid id, int atMost, CancellationToken ct) =>
        await PointingAtAnyAsync(type, field, [id], atMost, ct);

    /// <summary>The entries a field of each entry points at. One that is gone is an error naming the entry that points at it.</summary>
    public async Task<IReadOnlyDictionary<Guid, Content>> TargetsAsync(IEnumerable<Content> entries, string field, CancellationToken ct)
    {
        var wanted = entries
            .Select(e => new EntryReader(e, e.ContentType))
            .Select(e => (From: e, Id: e.Reference(field)))
            .Where(w => w.Id is not null)
            .ToList();
        var found = (await session.LoadManyAsync<Content>(ct, wanted.Select(w => w.Id!.Value).Distinct().ToArray())).ToDictionary(c => c.Id);
        return wanted.FirstOrDefault(w => !found.ContainsKey(w.Id!.Value)) is { From: { } from }
            ? throw from.Unreadable(field, "points at no entry of this school")
            : found;
    }

    public async Task<IReadOnlyList<Enrolment>> EnrolmentsAsync(IReadOnlyList<Content> entries, CancellationToken ct)
    {
        var years = await TargetsAsync(entries, "SchoolYear", ct);
        return [.. entries.Select(e => SchoolMapper.ToEnrolment(e, years[new EntryReader(e, SchoolTypes.Enrolment).RequiredReference("SchoolYear")]))];
    }

    public async Task<IReadOnlyList<Enrolment>> EnrolmentsOfAsync(Guid learner, CancellationToken ct) =>
        await EnrolmentsAsync(await PointingAtAsync(SchoolTypes.Enrolment, "Learner", learner, MostPerLearner, ct), ct);

    public async Task<IReadOnlyDictionary<Guid, Section>> SectionsAsync(IEnumerable<Content> enrolments, CancellationToken ct)
    {
        var sections = await TargetsAsync(enrolments, "Section", ct);
        var years = await TargetsAsync(sections.Values, "SchoolYear", ct);
        return sections.ToDictionary(
            s => s.Key,
            s => SchoolMapper.ToSection(s.Value, years[new EntryReader(s.Value, SchoolTypes.Section).RequiredReference("SchoolYear")]));
    }

    public Task<IReadOnlyList<Content>> RequirementsAsync(Guid schoolYear, CancellationToken ct) =>
        PointingAtAsync(SchoolTypes.DocumentRequirement, "SchoolYear", schoolYear, MostRequirements, ct);

    /// <summary>Every entry of a learner's ledger, all years, in the order they were posted.</summary>
    public async Task<IReadOnlyList<PostedEntry>> LedgerOfAsync(Guid learner, CancellationToken ct)
    {
        var enrolments = (await EnrolmentsOfAsync(learner, ct)).ToDictionary(e => Guid.Parse(e.Id));
        var entries = await PointingAtAnyAsync(SchoolTypes.LedgerEntry, "Enrolment", [.. enrolments.Keys], MostLedgerEntries, ct);
        return
        [
            .. entries
                .Select(e => (Entry: e, Read: new EntryReader(e, SchoolTypes.LedgerEntry)))
                .Select(e => (e.Entry, Sequence: e.Read.RequiredInt("Sequence"), Enrolment: e.Read.RequiredReference("Enrolment")))
                .Select(e => new PostedEntry(e.Sequence, e.Enrolment, SchoolMapper.ToLedgerEntry(e.Entry, enrolments[e.Enrolment])))
                .OrderBy(e => e.Sequence),
        ];
    }

    private async Task<IReadOnlyList<Content>> PointingAtAnyAsync(string type, string field, Guid[] ids, int atMost, CancellationToken ct)
    {
        var values = ids.Select(i => i.ToString()).ToArray();
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql("d.data -> 'Data' ->> ? = ANY(?)", field, values))
            .OrderBy(c => c.Id)
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost
            ? found
            : throw new UnreadableRecordException($"More than {atMost} {type} entries were found, so the answer would be incomplete.");
    }
}
