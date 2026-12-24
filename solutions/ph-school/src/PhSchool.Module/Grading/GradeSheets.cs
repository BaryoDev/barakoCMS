using System.Text.Json;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>Loads what the grades of a section are made of.</summary>
internal sealed class GradeSheets(IQuerySession session)
{
    private readonly SchoolEntries _entries = new(session);

    /// <param name="entry">The section.</param>
    /// <param name="only">One class of it, or null for all.</param>
    /// <param name="ct">Stops the reads.</param>
    public async Task<GradeSheet> OfSectionAsync(Content entry, Guid? only, CancellationToken ct)
    {
        var read = new EntryReader(entry, SchoolTypes.Section);
        var yearId = read.RequiredReference("SchoolYear");
        var section = SchoolMapper.ToSection(entry, (await _entries.TargetsAsync([entry], "SchoolYear", ct)).Values.Single());
        var adoption = await PolicyAsync(yearId, section.SchoolYear, section.GradeLevel, ct);
        var classes = await ClassesAsync(entry.Id, section.GradeLevel, only, ct);
        var roster = new SectionRoster(_entries);
        var listed = await roster.EnrolmentsAsync(entry.Id, ct);
        var earlier = await new EarlierRecords(_entries).OfAsync(listed.Here, ct);
        var records = new SheetRecords(_entries, classes, [.. earlier.SelectMany(e => e)]);
        var ratings = await records.OfLearnersAsync(SchoolTypes.LearningRating, ct);
        var yearEnd = await records.OfLearnersAsync(SchoolTypes.YearEndRating, ct);
        var states = await TermStates.OfAsync(_entries, records.Classes, ct);
        return new GradeSheet
        {
            SectionId = entry.Id,
            Section = section,
            Adviser = read.Reference("Adviser"),
            Policy = adoption.Policy,
            AdoptionRecorded = adoption.Recorded,
            Terms = await TermsAsync(yearId, ct),
            Classes = classes,
            Members = await roster.HereAsync(entry.Id, listed, ct),
            Moved = await roster.MovedAsync(entry.Id, listed, ct),
            Earlier = earlier,
            Decisions = await DecisionsAsync([.. listed.Here.Select(e => e.Id)], ct),
            Items = (await records.OfClassesAsync(SchoolTypes.ClassRecordItem, ct)).Select(ToItem).OrderBy(i => i.GivenOn).ThenBy(i => i.Id).ToLookup(i => (i.Class, i.Term)),
            Scores = (await records.OfLearnersAsync(SchoolTypes.Score, ct)).Where(s => !Clearing.IsCleared(s))
                .ToDictionary(s => (s.RequiredReference("Item"), s.RequiredReference("Enrolment")), s => s.RequiredDecimal("Points")),
            Excuses = (await records.OfLearnersAsync(SchoolTypes.ScoreExcuse, ct)).ToDictionary(
                e => (e.RequiredReference("Item"), e.RequiredReference("Enrolment")), e => new SheetExcuse(e.RequiredText("Reason"), e.RequiredReference("ApprovedBy"))),
            Outside = (await records.OfLearnersAsync(SchoolTypes.OutsideGrade, ct)).ToDictionary(
                g => (g.RequiredReference("Class"), g.RequiredReference("Term"), g.RequiredReference("Enrolment")),
                g => (g.RequiredText("School"), g.RequiredInt("Grade"), g.RequiredText("Evidence"))),
            Ratings = ratings.Where(r => !Clearing.IsCleared(r)).ToDictionary(
                r => (r.RequiredReference("Class"), r.RequiredReference("Term"), r.RequiredReference("Enrolment")), r => new SheetRating(r.RequiredText("Code"), r.Text("Narrative"))),
            YearEndRatings = yearEnd.Where(r => !Clearing.IsCleared(r)).ToDictionary(
                r => (r.RequiredReference("Class"), r.RequiredReference("Enrolment")), r => r.RequiredText("Code")),
            RatingEntries = ratings.Concat(yearEnd).ToDictionary(r => (r.RequiredReference("Class"), r.Reference("Term"), r.RequiredReference("Enrolment")), r => r.EntryId),
            States = states,
            Locked = await LockedAsync(states, ct),
            Rules = adoption.Rules,
        };
    }

    private async Task<IReadOnlyDictionary<(Guid Class, Guid Term), KeptGrades>> LockedAsync(IReadOnlyDictionary<(Guid Class, Guid Term), TermState> states, CancellationToken ct)
    {
        Guid[] ids = [.. states.Where(s => s.Value.Locked).Select(s => LockedTerm.IdOf(s.Key.Class, s.Key.Term, s.Value.Steps))];
        return (await session.LoadManyAsync<LockedTerm>(ct, ids)).ToDictionary(l => (l.Class, l.Term), l => KeptGrades.Parse(l.Grades));
    }

    private async Task<IReadOnlyDictionary<(Guid Class, Guid Term, Guid Enrolment), MovedTermDecision>> DecisionsAsync(Guid[] enrolments, CancellationToken ct) =>
        (await _entries.PointingAtAnyAsync(SchoolTypes.MovedTermDecision, "Enrolment", enrolments, SchoolEntries.MostInASchool, ct))
            .Select(e => new EntryReader(e, SchoolTypes.MovedTermDecision))
            .ToDictionary(
                d => (d.RequiredReference("Class"), d.RequiredReference("Term"), d.RequiredReference("Enrolment")),
                d => new MovedTermDecision(d.RequiredChoice("Choice", Choices.MovedTermChoices), d.Reference("FromClass"), d.RequiredText("Reason"), d.Reference("By")));

    /// <summary>The rules for a grade level as this school adopted them. Nothing recorded means as they are written.</summary>
    public async Task<(Answer<GradingPolicy> Policy, bool Recorded, string Rules)> PolicyAsync(Guid year, SchoolYear schoolYear, GradeLevel gradeLevel, CancellationToken ct)
    {
        var recorded = await _entries.PointingAtAsync(SchoolTypes.GradingPolicy, "SchoolYear", year, 1, ct);
        if (recorded is not [var entry])
        {
            return (GradingPolicyTable.For(schoolYear, gradeLevel), false, string.Empty);
        }

        var weights = await _entries.PointingAtAsync(SchoolTypes.ApprovedWeights, "Policy", entry.Id, SchoolEntries.MostPerLearner, ct);
        var adopted = AdoptedPolicy.Read(new EntryReader(entry, SchoolTypes.GradingPolicy), [.. weights.Select(w => new EntryReader(w, SchoolTypes.ApprovedWeights))]);
        return (GradingPolicyTable.For(schoolYear, gradeLevel, adopted.Adoption, adopted.Choices, adopted.Changes), true, JsonSerializer.Serialize(new { Policy = entry.Data, Weights = weights.Select(w => w.Data) }));
    }

    public async Task<IReadOnlyList<SheetTerm>> TermsAsync(Guid year, CancellationToken ct) =>
    [
        .. (await _entries.PointingAtAsync(SchoolTypes.Term, "SchoolYear", year, SchoolEntries.MostPerLearner, ct))
            .Select(t => new EntryReader(t, SchoolTypes.Term))
            .Select(t => new SheetTerm(t.EntryId, t.RequiredInt("Number"), t.RequiredDate("StartsOn"), t.RequiredDate("EndsOn"), t.Int("ClassDays")))
            .OrderBy(t => t.Number),
    ];

    private async Task<IReadOnlyList<SheetClass>> ClassesAsync(Guid section, GradeLevel gradeLevel, Guid? only, CancellationToken ct)
    {
        var entries = await _entries.PointingAtAsync(SchoolTypes.Class, "Section", section, SchoolEntries.MostPerLearner, ct);
        return await SheetClasses.ReadAsync(_entries, [.. entries.Where(c => only is null || c.Id == only)], gradeLevel, ct);
    }

    private static SheetItem ToItem(EntryReader item) => new(
        item.EntryId, item.RequiredReference("Class"), item.RequiredReference("Term"), item.RequiredText("Title"), item.RequiredText("Component"),
        item.RequiredDecimal("HighestPossibleScore"), item.RequiredDate("GivenOn"));
}

/// <summary>Reads the records of a section's classes, and those its learners have in other classes.</summary>
internal sealed class SheetRecords(SchoolEntries entries, IReadOnlyList<SheetClass> classes, IReadOnlyList<EarlierRecord> earlier)
{
    private const int MostInASection = 60000;

    private readonly Guid[] _own = [.. classes.Select(c => c.Id)];
    private readonly HashSet<(Guid Class, Guid Enrolment)> _earlier = [.. earlier.Select(e => (e.Class.Id, e.Enrolment))];

    public Guid[] Classes { get; } = [.. classes.Select(c => c.Id).Concat(earlier.Select(e => e.Class.Id)).Distinct()];

    public async Task<IReadOnlyList<EntryReader>> OfClassesAsync(string type, CancellationToken ct) => Read(type, await entries.PointingAtAnyAsync(type, "Class", Classes, MostInASection, ct));

    /// <summary>Of an earlier class only what is about the learners of this section.</summary>
    public async Task<IReadOnlyList<EntryReader>> OfLearnersAsync(string type, CancellationToken ct)
    {
        var own = await entries.PointingAtAnyAsync(type, "Class", _own, MostInASection, ct);
        var theirs = await entries.PointingAtAnyAsync(type, "Enrolment", [.. _earlier.Select(e => e.Enrolment).Distinct()], MostInASection, ct);
        return
        [
            .. Read(type, own),
            .. Read(type, theirs).Where(r => !_own.Contains(r.RequiredReference("Class")) && _earlier.Contains((r.RequiredReference("Class"), r.RequiredReference("Enrolment")))),
        ];
    }

    private static IReadOnlyList<EntryReader> Read(string type, IReadOnlyList<Content> found) =>
        [.. found.Select(e => new EntryReader(e, type)).Where(r => r.YesNo("Cancelled") != true)];
}
