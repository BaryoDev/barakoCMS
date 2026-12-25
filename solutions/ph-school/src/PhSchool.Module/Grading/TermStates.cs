using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Grading;

/// <summary>Whether the grades of one class in one term can change, and the last step that made it so.</summary>
/// <param name="Steps">Locks and reopenings so far. An even number is open.</param>
internal sealed record TermState(bool Locked, int Steps, Guid? By, string? At, string? Reason)
{
    public static readonly TermState NeverLocked = new(false, 0, null, null, null);
}

/// <summary>Locks and reopenings are entries that stay, so the state of a term is the last of them.</summary>
internal static class TermStates
{
    /// <summary>Taken by every write that can change a grade of the class, so none slips in beside a lock.</summary>
    public static Task HoldClassAsync(IDocumentSession session, Guid taught, CancellationToken ct) => SchoolLock.HoldAsync(session, SchoolLock.ClassKey(taught), ct);

    /// <summary>Taken before the class by a lock or reopening, and by a change to the school's grading policy.</summary>
    public static Task HoldYearAsync(IDocumentSession session, Guid year, CancellationToken ct) => SchoolLock.HoldAsync(session, SchoolLock.YearKey(year), ct);

    /// <summary>Taken by attendance of a section, and by a lock or reopening between the year and the class.</summary>
    public static Task HoldSectionAsync(IDocumentSession session, Guid section, CancellationToken ct) => SchoolLock.HoldAsync(session, SchoolLock.AttendanceKey(section), ct);

    /// <summary>Whether every class of a section locked the term a day is in. One that locked early does not stop the adviser.</summary>
    public static async Task<bool> IsClosedAsync(SchoolEntries entries, EntryReader section, DateOnly day, CancellationToken ct)
    {
        var classes = (await entries.PointingAtAsync(SchoolTypes.Class, "Section", section.EntryId, SchoolEntries.MostPerLearner, ct)).Select(c => c.Id).ToArray();
        if (classes.Length == 0)
        {
            return false;
        }

        var terms = (await entries.PointingAtAsync(SchoolTypes.Term, "SchoolYear", section.RequiredReference("SchoolYear"), SchoolEntries.MostPerLearner, ct))
            .Select(t => new EntryReader(t, SchoolTypes.Term))
            .Where(t => t.RequiredDate("StartsOn") <= day && day <= t.RequiredDate("EndsOn"));
        var states = await OfAsync(entries, classes, ct);
        return terms.Any(t => classes.All(c => states.TryGetValue((c, t.EntryId), out var state) && state.Locked));
    }

    /// <summary>Whether every class of a section has locked every term it is taught in.</summary>
    public static async Task<bool> IsYearClosedAsync(SchoolEntries entries, EntryReader section, CancellationToken ct)
    {
        var classes = (await entries.PointingAtAsync(SchoolTypes.Class, "Section", section.EntryId, SchoolEntries.MostPerLearner, ct)).Select(c => new EntryReader(c, SchoolTypes.Class)).ToList();
        var terms = (await entries.PointingAtAsync(SchoolTypes.Term, "SchoolYear", section.RequiredReference("SchoolYear"), SchoolEntries.MostPerLearner, ct))
            .Select(t => new EntryReader(t, SchoolTypes.Term))
            .ToList();
        var states = await OfAsync(entries, [.. classes.Select(c => c.EntryId)], ct);
        return classes.Count > 0 && terms.Count > 0 && classes.TrueForAll(c => terms
            .Where(t => SheetClasses.TermsTaughtOf(c)?.Contains(t.RequiredInt("Number")) != false)
            .All(t => states.TryGetValue((c.EntryId, t.EntryId), out var state) && state.Locked));
    }

    public static async Task<IReadOnlyDictionary<(Guid Class, Guid Term), TermState>> OfAsync(SchoolEntries entries, Guid[] classes, CancellationToken ct)
    {
        var steps = new List<(Guid Class, Guid Term, TermState State)>();
        foreach (var type in new[] { SchoolTypes.TermLock, SchoolTypes.TermReopening })
        {
            steps.AddRange((await entries.PointingAtAnyAsync(type, "Class", classes, SchoolEntries.MostInASchool, ct))
                .Select(e => new EntryReader(e, type))
                .Select(r => (
                    r.RequiredReference("Class"), r.RequiredReference("Term"),
                    new TermState(type == SchoolTypes.TermLock, r.RequiredInt("Step"), r.Reference("By"), r.Text("At"), r.Text("Reason")))));
        }

        return steps.GroupBy(s => (s.Class, s.Term)).ToDictionary(g => g.Key, g => g.MaxBy(s => s.State.Steps).State);
    }

    public static async Task<TermState> OfAsync(SchoolEntries entries, Guid taught, Guid term, CancellationToken ct) =>
        (await OfAsync(entries, [taught], ct)).GetValueOrDefault((taught, term), TermState.NeverLocked);

    /// <summary>Whether any term of any of these classes is locked now.</summary>
    public static async Task<bool> AnyLockedAsync(SchoolEntries entries, Guid[] classes, CancellationToken ct) =>
        classes.Length > 0 && (await OfAsync(entries, classes, ct)).Values.Any(s => s.Locked);
}
