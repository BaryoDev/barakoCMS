using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Forms;

/// <summary>What the caller says about the form they want.</summary>
internal sealed record FormAsk(Guid? Section, Guid? Learner, int? SchoolYear, string? Month, DateOnly? AsOf);

/// <summary>Either the values of a form, or a status and what to tell the person.</summary>
internal sealed record LoadedForm(FormContent? Content, int Status = StatusCodes.Status200OK, string? Refusal = null);

/// <summary>Reads what a form is about, as far as the caller may see it.</summary>
internal sealed class FormLoader(SchoolCaller caller, SchoolEntries entries, SectionRoster roster, ISensitivityService sensitivity, ICallerCapabilities capabilities)
{
    private static readonly string[] HiddenFromSome = ["Lrn", "BirthDate"];

    private static readonly LoadedForm NotFound = new(null, StatusCodes.Status404NotFound);

    private static readonly LoadedForm NotAllowed = new(null, StatusCodes.Status403Forbidden);

    public async Task<LoadedForm> LoadAsync(OfficialForm form, FormSource source, FormAsk ask, HttpContext http, CancellationToken ct) => source.Subject switch
    {
        FormSubject.Section => await OfSectionAsync(source, ask, http, ct),
        FormSubject.Learner => await OfLearnerAsync(form, ask, http, ct),
        _ => await OfYearAsync(ask, http, ct),
    };

    private async Task<LoadedForm> OfSectionAsync(FormSource source, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (ask.Section is not { } id)
        {
            return Unasked("This form is filled from one section. Send its id as 'sectionId'.");
        }

        if (await caller.FindReadableAsync(http.User, SchoolTypes.Section, id, ct) is not { } entry)
        {
            return NotFound;
        }

        var section = SchoolMapper.ToSection(entry, (await entries.TargetsAsync([entry], "SchoolYear", ct)).Values.Single());
        if (source.Grades is { } grades && (section.GradeLevel.Value < grades.From || section.GradeLevel.Value > grades.To))
        {
            return new LoadedForm(
                null, StatusCodes.Status422UnprocessableEntity,
                $"This form is for {(grades.From == grades.To ? new GradeLevel(grades.From).ToString() : $"Grades {grades.From} to {grades.To}")}, and the section is {section.GradeLevel}.");
        }

        DateOnly month = default;
        if (source.Kind == FormKind.Month && !DateOnly.TryParseExact($"{ask.Month}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out month))
        {
            return Unasked("This form is about one month. Send it as 'month', written yyyy-MM.");
        }

        // Somebody who moved is on the attendance of both sections, and on every other form where they are now.
        var enrolments = source.Kind == FormKind.Month
            ? await EverHereAsync(id, ct)
            : await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", id, SchoolEntries.MostInASection, ct);
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        if (!await SeesAllAsync(learners.Values, http, ct))
        {
            return NotAllowed;
        }

        IReadOnlyList<SectionMember> members =
            [.. (await entries.EnrolmentsAsync(enrolments, ct)).Select(e => new SectionMember(e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))];
        var profile = await entries.ProfileAsync(ct);
        return source.Kind switch
        {
            FormKind.Health => await OfHealthAsync(profile, section, members, ask.AsOf, http, ct),
            FormKind.Month => await OfMonthAsync(profile, section, month, Stays(id, enrolments, members), http, ct),
            _ => new LoadedForm(SectionForm.Of(profile, section, members)),
        };
    }

    /// <summary>The form shows health records, so filling forms is not enough to have it.</summary>
    private async Task<LoadedForm> OfHealthAsync(
        Content? profile, Section section, IReadOnlyList<SectionMember> members, DateOnly? asOf, HttpContext http, CancellationToken ct)
    {
        if (!await capabilities.HoldsAsync(http.User, SchoolCapabilities.ReadHealthRecords, ct))
        {
            return NotAllowed;
        }

        var measured = await entries.HealthRecordsAsync(members.Select(m => Guid.Parse(m.Enrolment.Id)), ct);
        return new LoadedForm(HealthForm.Of(profile, section, members, measured, asOf));
    }

    private async Task<IReadOnlyList<Content>> EverHereAsync(Guid section, CancellationToken ct)
    {
        var listed = await roster.EnrolmentsAsync(section, ct);
        return [.. listed.Here, .. listed.Moved];
    }

    private static IReadOnlyList<MonthStay> Stays(Guid section, IReadOnlyList<Content> enrolments, IReadOnlyList<SectionMember> members) =>
    [
        .. from pair in enrolments.Select(e => new EntryReader(e, SchoolTypes.Enrolment)).Zip(members)
           let transferred = pair.First.RequiredChoice("Origin", Choices.Origins) == LearnerOrigin.TransferredIn
           from stay in SectionMoves.StaysIn(pair.First, section, pair.Second.Enrolment.LeftOn)
           select new MonthStay(pair.Second, stay.First, stay.Last, transferred && !stay.FromAnother, stay.FromAnother, stay.ToAnother),
    ];

    private async Task<LoadedForm> OfMonthAsync(
        Content? profile, Section section, DateOnly month, IReadOnlyList<MonthStay> stays, HttpContext http, CancellationToken ct)
    {
        var attendance = await entries.AttendanceOfMonthAsync(Guid.Parse(section.Id), month, ct);

        // One stands for all: a rule on attendance goes by the section, and they are of one section.
        return attendance is [var one, ..] && !await caller.MayAsync(http.User, "read", one, ct)
            ? NotAllowed
            : new LoadedForm(MonthForm.Of(profile, section, month, stays, attendance));
    }

    private async Task<LoadedForm> OfLearnerAsync(OfficialForm form, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (ask.Learner is not { } id)
        {
            return Unasked("This form is filled from one learner. Send its id as 'learnerId'.");
        }

        if (await caller.FindReadableAsync(http.User, SchoolTypes.Learner, id, ct) is not { } entry)
        {
            return NotFound;
        }

        if (!await SeesAllAsync([entry], http, ct))
        {
            return NotAllowed;
        }

        var enrolments = await entries.PointingAtAsync(SchoolTypes.Enrolment, "Learner", id, SchoolEntries.MostPerLearner, ct);
        return new LoadedForm(LearnerForm.Of(
            form.Map.Form, await entries.ProfileAsync(ct), SchoolMapper.ToLearner(entry), await entries.EnrolmentsAsync(enrolments, ct),
            await entries.SectionsAsync(enrolments, ct)));
    }

    private async Task<LoadedForm> OfYearAsync(FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (ask.SchoolYear is not { } start)
        {
            return Unasked("This form is about a school year. Send the calendar year it starts in as 'schoolYear'.");
        }

        return await entries.YearAsync(start, ct) is { } year && await caller.MayAsync(http.User, "read", year, ct)
            ? new LoadedForm(SummaryForm.Of(await entries.ProfileAsync(ct), SchoolMapper.ToSchoolYear(year)))
            : NotFound;
    }

    private static LoadedForm Unasked(string why) => new(null, StatusCodes.Status400BadRequest, why);

    /// <summary>A form shows the LRN and birth date, so a role that may not see them may not have the form.</summary>
    public async Task<bool> SeesAllAsync(IEnumerable<Content> learners, HttpContext http, CancellationToken ct)
    {
        foreach (var learner in learners)
        {
            var shown = new Dictionary<string, object>(learner.Data);
            await sensitivity.ApplyAsync(learner, shown, http, ct);
            if (!await caller.MayAsync(http.User, "read", learner, ct) || HiddenFromSome.Any(f => learner.Data.ContainsKey(f) && !shown.ContainsKey(f)))
            {
                return false;
            }
        }

        return true;
    }
}
