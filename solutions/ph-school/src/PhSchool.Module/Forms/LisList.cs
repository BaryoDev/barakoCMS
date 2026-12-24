using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms.Lis;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Forms;

/// <summary>One learner of the list a person types in the LIS from.</summary>
internal sealed record LisEntry(Enrolment Enrolment, Learner Learner, Section? Section, EntryReader Kept, EntryReader? Guardian, DateOnly? FirstAttendance)
{
    public LisLearner ToLis() => new(
        Learner.Lrn, Learner.LastName, Learner.FirstName, Learner.MiddleName, Learner.Sex, Learner.BirthDate, Enrolment.GradeLevel, Section?.Name,
        FirstAttendance, SchoolMapper.ToName(Kept.Text("MothersMaidenName")), Guardian?.RequiredText("Name"), Guardian?.Text("Relationship"));
}

/// <summary>Either the list, or a status and what to tell the person.</summary>
internal sealed record LoadedList(IReadOnlyList<LisEntry> Learners, SchoolYear? Year, int Status = StatusCodes.Status200OK, string? Refusal = null)
{
    public static LoadedList Refuse(int status, string? why = null) => new([], null, status, why);
}

/// <summary>The learners of one section or of a whole school year who are in school, by grade level, section and name.</summary>
internal sealed class LisList(SchoolCaller caller, SchoolEntries entries, LearnerSight sight)
{
    public async Task<LoadedList> LoadAsync(Guid? sectionId, int? startYear, HttpContext http, CancellationToken ct)
    {
        if (sectionId is null == startYear is null)
        {
            return LoadedList.Refuse(StatusCodes.Status400BadRequest, "Send either 'sectionId' for one section or 'schoolYear', the calendar year it starts in, for the whole school.");
        }

        var about = sectionId is { } id
            ? await caller.FindReadableAsync(http.User, SchoolTypes.Section, id, ct)
            : await entries.YearAsync(startYear!.Value, ct) is { } found && await caller.MayAsync(http.User, "read", found, ct) ? found : null;
        if (about is null)
        {
            return LoadedList.Refuse(StatusCodes.Status404NotFound);
        }

        var year = sectionId is null ? about : (await entries.TargetsAsync([about], "SchoolYear", ct)).Values.Single();
        var enrolments = (sectionId is null
                ? await entries.PointingAtAsync(SchoolTypes.Enrolment, "SchoolYear", year.Id, SchoolEntries.MostInASchool, ct)
                : await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", about.Id, SchoolEntries.MostInASection, ct))
            .Where(e => e.LifecycleState is nameof(EnrolmentStatus.Enrolled) or nameof(EnrolmentStatus.Completed))
            .ToList();
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        return await sight.SeesAllAsync(learners.Values, http, ct)
            ? new LoadedList(await ReadAsync(enrolments, learners, ct), SchoolMapper.ToSchoolYear(year))
            : LoadedList.Refuse(StatusCodes.Status403Forbidden);
    }

    private async Task<IReadOnlyList<LisEntry>> ReadAsync(IReadOnlyList<Content> enrolments, IReadOnlyDictionary<Guid, Content> learners, CancellationToken ct)
    {
        var sections = await entries.SectionsAsync(enrolments, ct);
        // The first one the school entered, as the enrolment form names one.
        var guardians = (await entries.PointingAtAnyAsync(SchoolTypes.Guardian, "Learner", [.. learners.Keys], SchoolEntries.MostInASchool * 4, ct))
            .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id)
            .Select(g => new EntryReader(g, SchoolTypes.Guardian))
            .ToLookup(g => g.RequiredReference("Learner"));
        return
        [
            .. enrolments.Zip(await entries.EnrolmentsAsync(enrolments, ct), (entry, enrolment) =>
                {
                    var learner = learners[Guid.Parse(enrolment.LearnerId)];
                    return new LisEntry(
                        enrolment, SchoolMapper.ToLearner(learner), enrolment.SectionId is { } section ? sections[Guid.Parse(section)] : null,
                        new EntryReader(learner, SchoolTypes.Learner), guardians[learner.Id].FirstOrDefault(),
                        new EntryReader(entry, SchoolTypes.Enrolment).Date("FirstAttendance"));
                })
                .OrderBy(e => e.Enrolment.GradeLevel.Value)
                .ThenBy(e => e.Section?.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => PersonNames.Display(e.Learner), FilipinoNameOrder.Instance)
                .ThenBy(e => e.Enrolment.Id, StringComparer.Ordinal),
        ];
    }
}
