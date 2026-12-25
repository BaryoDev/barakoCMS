using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Install;

/// <param name="Kept">The terms whose grades were kept now, in words.</param>
/// <param name="NotKept">Sections that could not be read, with why. They are tried again at the next start.</param>
internal sealed record KeptAtUpdate(IReadOnlyList<string> Kept, IReadOnlyList<string> NotKept)
{
    public static readonly KeptAtUpdate Nothing = new([], []);
}

/// <summary>
/// A term that was locked by a version that kept no grades would still change with its records. Its grades are kept
/// once, as they are at the update, and marked so. What they were on the day of the lock is not known any more.
/// </summary>
internal sealed class OldLocks(IDocumentSession session, TimeProvider clock)
{
    private readonly SchoolEntries _entries = new(session);

    /// <summary>Stages the grades. The caller commits them.</summary>
    public async Task<KeptAtUpdate> StageAsync(CancellationToken ct)
    {
        Guid[] classes = [.. (await session.Query<Content>().Where(c => c.ContentType == SchoolTypes.TermLock).ToListAsync(ct))
            .Select(l => new EntryReader(l, SchoolTypes.TermLock).Reference("Class")).OfType<Guid>().Distinct()];
        var locked = (await TermStates.OfAsync(_entries, classes, ct)).Where(s => s.Value.Locked)
            .ToDictionary(s => LockedTerm.IdOf(s.Key.Class, s.Key.Term, s.Value.Steps), s => (s.Key.Class, s.Key.Term, State: s.Value));
        Guid[] ids = [.. locked.Keys];
        var kept = (await session.Query<LockedTerm>().Where(l => l.Id.IsOneOf(ids)).Select(l => l.Id).ToListAsync(ct)).ToHashSet();
        var without = locked.Where(l => !kept.Contains(l.Key)).Select(l => l.Value).ToLookup(l => l.Class);
        if (without.Count == 0)
        {
            return KeptAtUpdate.Nothing;
        }

        var (said, unread) = (new List<string>(), new List<string>());
        foreach (var section in (await _entries.LoadAsync(without.Select(w => w.Key), ct)).Values.GroupBy(c => new EntryReader(c, SchoolTypes.Class).RequiredReference("Section")))
        {
            if (await session.LoadAsync<Content>(section.Key, ct) is not { } entry)
            {
                unread.Add($"section {section.Key}: it is not there.");
                continue;
            }

            try
            {
                var sheet = await new GradeSheets(session).OfSectionAsync(entry, null, ct);
                foreach (var (taught, term, state) in section.SelectMany(c => without[c.Id]))
                {
                    var of = sheet.Terms.Single(t => t.Id == term);
                    var grades = LockedTerm.Of(sheet, taught, of, state.Steps, state.At ?? clock.Now());
                    grades.KeptAtUpdate = clock.Now();
                    session.Store(grades);
                    said.Add($"{sheet.Classes.Single(c => c.Id == taught).Area} in {sheet.Section.Name}, {sheet.Section.SchoolYear}, term {of.Number}");
                }
            }
            catch (Exception e) when (e is UnreadableRecordException or InvalidOperationException)
            {
                unread.Add($"section {section.Key}: {e.Message}");
            }
        }

        return new KeptAtUpdate(said, unread);
    }
}
