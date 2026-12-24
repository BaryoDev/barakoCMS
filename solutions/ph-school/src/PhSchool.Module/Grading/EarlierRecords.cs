using barakoCMS.Models;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>A class outside the learner's section, or an earlier stay in it, that has records of the learner.</summary>
/// <param name="Class">The class that has them.</param>
/// <param name="Enrolment">The enrolment they are about. A learner who left and came back has another one.</param>
/// <param name="Section">The name of the section.</param>
/// <param name="GoneOn">The first day the learner was not there any more, or null when nobody recorded it.</param>
/// <param name="Stays">Every time the learner was there. None when nobody recorded it.</param>
internal sealed record EarlierRecord(SheetClass Class, Guid Enrolment, string Section, DateOnly? GoneOn, IReadOnlyList<SectionStay> Stays);

/// <summary>What the head of the school decided about a term in which a learner moved.</summary>
internal enum MovedTermChoice
{
    ThisSection,
    EarlierSection,
    BothSections,
    NotCounted,
}

/// <param name="Choice">What counts.</param>
/// <param name="FromClass">The class whose record counts, when it is one of the earlier ones.</param>
/// <param name="Reason">Why.</param>
/// <param name="By">Who recorded it.</param>
internal sealed record MovedTermDecision(MovedTermChoice Choice, Guid? FromClass, string Reason, Guid? By);

/// <summary>Finds the records learners have in classes they are not in now. A grade belongs to the learner, so they count or wait for a decision.</summary>
internal sealed class EarlierRecords(SchoolEntries entries)
{
    /// <summary>By the enrolment the learner has now, the latest first.</summary>
    /// <param name="members">The enrolments asked about, all of one school year.</param>
    /// <param name="ct">Stops the reads.</param>
    public async Task<ILookup<Guid, EarlierRecord>> OfAsync(IReadOnlyList<Content> members, CancellationToken ct)
    {
        var stays = await StaysAsync(members, ct);
        var recorded = await entries.RecordsOfClassesAsync("Enrolment", [.. stays.Select(s => s.Stay.EntryId).Distinct()], ct);
        var classes = await entries.LoadAsync(recorded.Select(r => r.Class), ct);
        var sections = (await entries.TargetsAsync(classes.Values, "Section", ct)).ToDictionary(s => s.Key, s => new EntryReader(s.Value, SchoolTypes.Section));
        var built = new Dictionary<Guid, (SheetClass Class, EntryReader Section)>();
        foreach (var level in classes.Values.GroupBy(c => sections[SectionOf(c)].RequiredGradeLevel("GradeLevel")))
        {
            foreach (var one in await SheetClasses.ReadAsync(entries, [.. level], level.Key, ct))
            {
                built[one.Id] = (one, sections[SectionOf(one.Entry)]);
            }
        }

        return (
            from s in stays
            from r in recorded
            where r.Enrolment == s.Stay.EntryId
            let taught = built[r.Class]
            // What the class the learner is in now has of this enrolment is not earlier.
            where s.Stay.EntryId != s.Now || s.Stay.Reference("Section") != taught.Section.EntryId
            let gone = SectionMoves.LeftOn(s.Stay, taught.Section.EntryId) ?? s.Stay.Date("LeftOn")
            orderby gone descending, taught.Class.Id
            select (s.Now, Record: new EarlierRecord(taught.Class, s.Stay.EntryId, taught.Section.RequiredText("Name"), gone, SectionMoves.StaysIn(s.Stay, taught.Section.EntryId))))
            .ToLookup(f => f.Now, f => f.Record);
    }

    private static Guid SectionOf(Content taught) => new EntryReader(taught, SchoolTypes.Class).RequiredReference("Section");

    /// <summary>Each enrolment itself, and for one that stands those the learner left earlier in the same year and grade level.</summary>
    private async Task<IReadOnlyList<(Guid Now, EntryReader Stay)>> StaysAsync(IReadOnlyList<Content> members, CancellationToken ct)
    {
        var own = members.Select(m => (Read: new EntryReader(m, SchoolTypes.Enrolment), IsLeft: HasLeft(m))).ToList();
        var standing = own.Where(m => !m.IsLeft).Select(m => m.Read).ToLookup(m => m.RequiredReference("Learner"));
        Guid[] learners = [.. standing.Select(s => s.Key)];
        var left = (await entries.PointingAtAnyAsync(SchoolTypes.Enrolment, "Learner", learners, Math.Max(1, learners.Length) * SchoolEntries.MostPerLearner, ct))
            .Where(HasLeft)
            .Select(e => new EntryReader(e, SchoolTypes.Enrolment))
            .SelectMany(e => standing[e.RequiredReference("Learner")].Where(m => m.SameAs(e, "SchoolYear") && m.SameAs(e, "GradeLevel")).Select(m => (m.EntryId, e)));
        return [.. own.Select(m => (m.Read.EntryId, m.Read)), .. left];
    }

    private static bool HasLeft(Content enrolment) => enrolment.LifecycleState is nameof(EnrolmentStatus.TransferredOut) or nameof(EnrolmentStatus.Dropped);
}
