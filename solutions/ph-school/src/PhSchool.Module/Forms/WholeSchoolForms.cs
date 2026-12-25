using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Forms;

/// <summary>Reads what the forms about a whole school in one year are filled with. They hold no learner by name.</summary>
internal sealed class WholeSchoolForms(IQuerySession session, SchoolCaller caller, SchoolEntries entries, FormStays stays, TimeProvider clock, ICallerCapabilities capabilities)
{
    public async Task<LoadedForm> LoadAsync(FormSource source, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (ask.SchoolYear is not { } start)
        {
            return FormLoader.Unasked("This form is about a school year. Send the calendar year it starts in as 'schoolYear'.");
        }

        DateOnly month = default;
        if (source.NeedsMonth && !FormLoader.IsMonth(ask.Month, out month))
        {
            return FormLoader.Unasked(FormLoader.NoMonth);
        }

        if (await entries.YearAsync(start, ct) is not { } year || !await caller.MayAsync(http.User, "read", year, ct))
        {
            return FormLoader.NotFound;
        }

        var sections = await entries.PointingAtAsync(SchoolTypes.Section, "SchoolYear", year.Id, SchoolEntries.MostInASection, ct);
        var profile = await entries.ProfileAsync(ct);
        return new LoadedForm(source.Kind switch
        {
            FormKind.Movement => MovementForm.Of(profile, SchoolMapper.ToSchoolYear(year), month, source.Grades!.Value, await MonthsAsync(source, sections, year, month, ct)),
            FormKind.Personnel => PersonnelForm.Of(profile, SchoolMapper.ToSchoolYear(year), await TeachersAsync(source, sections, year, ct), clock.Today()),
            FormKind.SeniorSummary => SeniorSummaryForm.Of(
                profile, SchoolMapper.ToSchoolYear(year), await SeesGradesAsync(http, ct) ? await EverybodyAsync([.. sections.Where(s => IsOf(source, s))], ct) : null),
            _ => await SummaryAsync(profile, year, sections, ask.GradeLevel, http, ct),
        });
    }

    private async Task<FormContent> SummaryAsync(Content? profile, Content year, IReadOnlyList<Content> sections, int? gradeLevel, HttpContext http, CancellationToken ct)
    {
        var members = await SeesGradesAsync(http, ct) ? await EverybodyAsync(sections, ct) : null;
        var lowest = members?.Where(m => m.GradeLevel > 0).Select(m => m.GradeLevel).DefaultIfEmpty(1).Min() ?? 1;
        return SummaryForm.Of(profile, SchoolMapper.ToSchoolYear(year), SummaryForm.FirstOf(gradeLevel ?? lowest), members);
    }

    private Task<bool> SeesGradesAsync(HttpContext http, CancellationToken ct) => capabilities.HoldsAsync(http.User, SchoolCapabilities.ReadAllGrades, ct);

    private static bool IsOf(FormSource source, Content section) => source.Has(new EntryReader(section, SchoolTypes.Section).RequiredGradeLevel("GradeLevel").Value);

    private async Task<IReadOnlyList<YearMember>> EverybodyAsync(IReadOnlyList<Content> sections, CancellationToken ct)
    {
        var everybody = new List<YearMember>();
        foreach (var section in sections)
        {
            var sheet = await new GradeSheets(session).OfSectionAsync(section, null, ct);
            var years = await new CardMaker(session).EndOfYearAsync(sheet, ct);
            everybody.AddRange(sheet.Members
                .Where(m => m.Enrolment.Status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed)
                .Select(m => new YearMember(m.Enrolment.GradeLevel.Value, m.Learner.Sex == Sex.Male, years[Guid.Parse(m.Enrolment.Id)], sheet.Section.TrackStrand)));
        }

        return everybody;
    }

    private async Task<IReadOnlyList<SectionMonth>> MonthsAsync(FormSource source, IReadOnlyList<Content> sections, Content year, DateOnly month, CancellationToken ct)
    {
        var found = new List<SectionMonth>();
        foreach (var entry in sections)
        {
            var section = SchoolMapper.ToSection(entry, year);
            if (source.Has(section.GradeLevel.Value))
            {
                var there = await stays.OfSectionAsync(entry.Id, ct);
                found.Add(new SectionMonth(section, there, MonthForm.Count(month, there, await entries.AttendanceOfMonthAsync(entry.Id, month, ct))));
            }
        }

        return found;
    }

    /// <summary>A teacher is known by the account, and one without a name there by nothing else, so nobody is merged by name.</summary>
    private async Task<IReadOnlyList<Teacher>> TeachersAsync(FormSource source, IReadOnlyList<Content> sections, Content year, CancellationToken ct)
    {
        var byId = sections.ToDictionary(s => s.Id, s => SchoolMapper.ToSection(s, year)).Where(s => source.Has(s.Value.GradeLevel.Value)).ToDictionary();
        var classes = await entries.PointingAtAnyAsync(SchoolTypes.Class, "Section", [.. byId.Keys], SchoolEntries.MostInASchool, ct);
        var subjects = await entries.TargetsAsync(classes, "Subject", ct);
        var taught = classes.Select(c => new EntryReader(c, SchoolTypes.Class))
            .ToLookup(c => c.RequiredReference("Teacher"));
        var advised = sections.Where(s => byId.ContainsKey(s.Id)).Select(s => new EntryReader(s, SchoolTypes.Section))
            .Where(s => s.Reference("Adviser") is not null).ToLookup(s => s.RequiredReference("Adviser"));
        return
        [
            .. taught.Select(t => t.Key).Union(advised.Select(a => a.Key)).Select(id => new Teacher(
                SchoolMapper.ToName(taught[id].Select(c => c.Text("TeacherName")).Concat(advised[id].Select(s => s.Text("AdviserName"))).FirstOrDefault(n => n is not null)),
                [
                    .. taught[id].GroupBy(c => c.RequiredReference("Subject"))
                        .Select(g => (new EntryReader(subjects[g.Key], SchoolTypes.Subject).RequiredText("Name"),
                            (IReadOnlyList<Section>)[.. g.Select(c => byId[c.RequiredReference("Section")]).OrderBy(s => s.GradeLevel.Value).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)]))
                        .OrderBy(s => s.Item1, StringComparer.OrdinalIgnoreCase),
                ],
                [.. advised[id].Select(s => byId[s.EntryId]).OrderBy(s => s.GradeLevel.Value).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)])),
        ];
    }
}
