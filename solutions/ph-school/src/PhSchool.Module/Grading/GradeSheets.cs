using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Grading;

/// <summary>Loads what the grades of a section are made of.</summary>
internal sealed class GradeSheets(IQuerySession session)
{
    private const int MostInASection = 60000;

    private static readonly EnrolmentStatus[] Listed =
        [EnrolmentStatus.Enrolled, EnrolmentStatus.Completed, EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped];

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
        Guid[] ids = [.. classes.Select(c => c.Id)];

        async Task<List<EntryReader>> OfClassesAsync(string type) =>
            [.. (await _entries.PointingAtAnyAsync(type, "Class", ids, MostInASection, ct)).Select(e => new EntryReader(e, type)).Where(r => r.YesNo("Cancelled") != true)];

        var items = (await OfClassesAsync(SchoolTypes.ClassRecordItem)).Select(ToItem).OrderBy(i => i.GivenOn).ThenBy(i => i.Id).ToList();
        var ratings = await OfClassesAsync(SchoolTypes.LearningRating);
        return new GradeSheet
        {
            SectionId = entry.Id,
            Section = section,
            Adviser = read.Reference("Adviser"),
            Policy = adoption.Policy,
            AdoptionRecorded = adoption.Recorded,
            Terms = await TermsAsync(yearId, ct),
            Classes = classes,
            Members = await MembersAsync(entry.Id, ct),
            Items = items.ToLookup(i => (i.Class, i.Term)),
            Scores = (await OfClassesAsync(SchoolTypes.Score)).Where(s => !Clearing.IsCleared(s))
                .ToDictionary(s => (s.RequiredReference("Item"), s.RequiredReference("Enrolment")), s => s.RequiredDecimal("Points")),
            Excuses = (await OfClassesAsync(SchoolTypes.ScoreExcuse)).ToDictionary(
                e => (e.RequiredReference("Item"), e.RequiredReference("Enrolment")), e => new SheetExcuse(e.RequiredText("Reason"), e.RequiredReference("ApprovedBy"))),
            Outside = (await OfClassesAsync(SchoolTypes.OutsideGrade)).ToDictionary(
                g => (g.RequiredReference("Class"), g.RequiredReference("Term"), g.RequiredReference("Enrolment")),
                g => (g.RequiredText("School"), g.RequiredInt("Grade"), g.RequiredText("Evidence"))),
            Ratings = ratings.ToDictionary(
                r => (r.RequiredReference("Class"), r.RequiredReference("Term"), r.RequiredReference("Enrolment")), r => new SheetRating(r.RequiredText("Code"), r.Text("Narrative"))),
            YearEndRatings = (await OfClassesAsync(SchoolTypes.YearEndRating)).ToDictionary(
                r => (r.RequiredReference("Class"), r.RequiredReference("Enrolment")), r => r.RequiredText("Code")),
            States = await TermStates.OfAsync(_entries, ids, ct),
        };
    }

    /// <summary>The rules for a grade level as this school adopted them. Nothing recorded means as they are written.</summary>
    public async Task<(Answer<GradingPolicy> Policy, bool Recorded)> PolicyAsync(Guid year, SchoolYear schoolYear, GradeLevel gradeLevel, CancellationToken ct)
    {
        var recorded = await _entries.PointingAtAsync(SchoolTypes.GradingPolicy, "SchoolYear", year, 1, ct);
        if (recorded is not [var entry])
        {
            return (GradingPolicyTable.For(schoolYear, gradeLevel), false);
        }

        var weights = await _entries.PointingAtAsync(SchoolTypes.ApprovedWeights, "Policy", entry.Id, SchoolEntries.MostPerLearner, ct);
        var adopted = AdoptedPolicy.Read(new EntryReader(entry, SchoolTypes.GradingPolicy), [.. weights.Select(w => new EntryReader(w, SchoolTypes.ApprovedWeights))]);
        return (GradingPolicyTable.For(schoolYear, gradeLevel, adopted.Adoption, adopted.Choices, adopted.Changes), true);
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
        var entries = (await _entries.PointingAtAsync(SchoolTypes.Class, "Section", section, SchoolEntries.MostPerLearner, ct))
            .Where(c => only is null || c.Id == only)
            .ToList();
        var subjects = await _entries.TargetsAsync(entries, "Subject", ct);
        var wholes = await _entries.TargetsAsync(entries, "PartOf", ct);
        return
        [
            .. entries.Select(entry =>
            {
                var read = new EntryReader(entry, SchoolTypes.Class);
                var area = new EntryReader(subjects[read.RequiredReference("Subject")], SchoolTypes.Subject).RequiredText("Name");
                var whole = read.Reference("PartOf") is { } id ? new EntryReader(wholes[id], SchoolTypes.Subject).RequiredText("Name") : null;
                return new SheetClass(
                    entry.Id, entry, area,
                    read.Choice("WeightGroup", Choices.WeightGroups) ?? LearningAreas.GroupOf(area, gradeLevel) ?? (whole is null ? null : LearningAreas.GroupOf(whole, gradeLevel)),
                    read.Decimal("Units"), whole, TermsTaughtOf(read), SchoolMapper.ToName(read.Text("TeacherName")));
            }).OrderBy(c => c.Whole ?? c.Area, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Area, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private async Task<IReadOnlyList<SectionMember>> MembersAsync(Guid section, CancellationToken ct)
    {
        var entries = await _entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", section, SchoolEntries.MostInASection, ct);
        var learners = await _entries.TargetsAsync(entries, "Learner", ct);
        return
        [
            .. (await _entries.EnrolmentsAsync(entries, ct))
                .Where(e => Listed.Contains(e.Status))
                .Select(e => new SectionMember(e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))
                .OrderBy(m => PersonNames.Display(m.Learner), FilipinoNameOrder.Instance)
                .ThenBy(m => m.Enrolment.Id, StringComparer.Ordinal),
        ];
    }

    private static SheetItem ToItem(EntryReader item) => new(
        item.EntryId, item.RequiredReference("Class"), item.RequiredReference("Term"), item.RequiredText("Title"), item.RequiredText("Component"),
        item.RequiredDecimal("HighestPossibleScore"), item.RequiredDate("GivenOn"));

    private static IReadOnlyList<int>? TermsTaughtOf(EntryReader taught) =>
        taught.Text("TermsTaught") is { } terms ? [.. terms.Split(',').Select(int.Parse).Distinct().Order()] : null;
}
