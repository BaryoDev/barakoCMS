using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Forms;

/// <summary>What the caller says about the form they want.</summary>
internal sealed record FormAsk(Guid? Section, Guid? Learner, int? SchoolYear, string? Month, DateOnly? AsOf, int? GradeLevel = null);

/// <summary>Either the values of a form, or a status and what to tell the person.</summary>
internal sealed record LoadedForm(FormContent? Content, int Status = StatusCodes.Status200OK, string? Refusal = null);

/// <summary>Reads what a form is about, as far as the caller may see it.</summary>
internal sealed class FormLoader(
    IQuerySession session, SchoolCaller caller, SchoolEntries entries, FormStays stays, LearnerSight sight, WholeSchoolForms wholeSchool, LisList lis,
    TimeProvider clock, ICallerCapabilities capabilities)
{
    public static readonly LoadedForm NotFound = new(null, StatusCodes.Status404NotFound);

    private static readonly LoadedForm NotAllowed = new(null, StatusCodes.Status403Forbidden);

    public async Task<LoadedForm> LoadAsync(OfficialForm form, FormSource source, FormAsk ask, HttpContext http, CancellationToken ct) => source.Subject switch
    {
        FormSubject.Section => await OfSectionAsync(source, ask, http, ct),
        FormSubject.Learner => await OfLearnerAsync(form, source, ask, http, ct),
        FormSubject.SectionOrSchoolYear => await OfLisAsync(ask, http, ct),
        _ => await wholeSchool.LoadAsync(source, ask, http, ct),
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
        if (source.Grades is { } grades && !source.Has(section.GradeLevel.Value))
        {
            return new LoadedForm(
                null, StatusCodes.Status422UnprocessableEntity,
                $"This form is for {(grades.From == grades.To ? new GradeLevel(grades.From).ToString() : $"{(grades.From == 0 ? "Kindergarten" : $"Grade {grades.From}")} to Grade {grades.To}")}, and the section is {section.GradeLevel}.");
        }

        DateOnly month = default;
        if (source.NeedsMonth && !IsMonth(ask.Month, out month))
        {
            return Unasked(NoMonth);
        }

        // Somebody who moved is on the attendance of both sections, and on every other form where they are now.
        var enrolments = source.Kind == FormKind.Month
            ? await stays.EverHereAsync(id, ct)
            : await entries.PointingAtAsync(SchoolTypes.Enrolment, "Section", id, SchoolEntries.MostInASection, ct);
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        if (!await sight.SeesAllAsync(learners.Values, http, ct))
        {
            return NotAllowed;
        }

        IReadOnlyList<SectionMember> members =
            [.. (await entries.EnrolmentsAsync(enrolments, ct)).Select(e => new SectionMember(e, SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))];
        var profile = await entries.ProfileAsync(ct);
        return source.Kind switch
        {
            FormKind.Health => await OfHealthAsync(profile, section, members, ask.AsOf, http, ct),
            FormKind.Month => await OfMonthAsync(profile, section, month, FormStays.Of(id, enrolments, members), await PlanAsync(source, entry, month, ct), http, ct),
            FormKind.Register => await OfRegisterAsync(profile, section, entry, enrolments, members, http, ct),
            FormKind.Books => new LoadedForm(BooksForm.Of(profile, section, members)),
            FormKind.SeniorCompleters => new LoadedForm(CompleterForm.Of(profile, section, members, await SeesGradesAsync(http, ct) ? await CompletersAsync(section, members, ct) : null)),
            FormKind.SeniorStatus => new LoadedForm(StatusForm.Of(profile, section, members, await SeesGradesAsync(http, ct) ? await YearsOfAsync(entry, ct) : null)),
            _ => new LoadedForm(SectionForm.Of(profile, section, members, await SeesGradesAsync(http, ct) ? await YearsOfAsync(entry, ct) : null)),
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

    private async Task<MonthPlan> PlanAsync(FormSource source, Content section, DateOnly month, CancellationToken ct) => source.DaysInAWeek == 6
        ? MonthPlan.OfSeniorHigh
        : MonthPlan.OfOurOwn((await DaysOfAsync(section, ct)).StartsOn, month);

    private async Task<YearDays> DaysOfAsync(Content section, CancellationToken ct)
    {
        var year = new EntryReader((await entries.TargetsAsync([section], "SchoolYear", ct)).Values.Single(), SchoolTypes.SchoolYear);
        // The form prints the day over the column.
        return new YearDays(year.Date("StartsOn"), year.Date("EndsOn"), new DateOnly(year.RequiredInt("StartYear"), 10, 31), clock.Today());
    }

    private async Task<LoadedForm> OfRegisterAsync(
        Content? profile, Section section, Content entry, IReadOnlyList<Content> enrolments, IReadOnlyList<SectionMember> members, HttpContext http, CancellationToken ct)
    {
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        var guardians = new List<EntryReader>();
        foreach (var guardian in (await entries.PointingAtAnyAsync(SchoolTypes.Guardian, "Learner", [.. learners.Keys], SchoolEntries.MostInASchool, ct)).OrderBy(g => g.CreatedAt).ThenBy(g => g.Id))
        {
            guardians.Add(await sight.AsShownAsync(guardian, http, ct));
        }

        var byLearner = guardians.ToLookup(g => g.RequiredReference("Learner"));
        var listed = new List<RegisterEntry>();
        foreach (var (read, member) in enrolments.Select(e => new EntryReader(e, SchoolTypes.Enrolment)).Zip(members).Where(p => HasAttended(p.Second.Enrolment.Status)))
        {
            var learner = Guid.Parse(member.Enrolment.LearnerId);
            listed.Add(new RegisterEntry(
                member, await sight.AsShownAsync(learners[learner], http, ct), [.. byLearner[learner]],
                read.RequiredChoice("Origin", Choices.Origins) == LearnerOrigin.TransferredIn, read.Date("FirstAttendance")));
        }

        return new LoadedForm(RegisterForm.Of(profile, section, listed, await stays.OfSectionAsync(entry.Id, ct), await DaysOfAsync(entry, ct)));
    }

    private static bool HasStayed(EnrolmentStatus status) => status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed;

    private static bool HasAttended(EnrolmentStatus status) =>
        status is EnrolmentStatus.Enrolled or EnrolmentStatus.Completed or EnrolmentStatus.TransferredOut or EnrolmentStatus.Dropped;

    private async Task<LoadedForm> OfMonthAsync(
        Content? profile, Section section, DateOnly month, IReadOnlyList<MonthStay> inIt, MonthPlan plan, HttpContext http, CancellationToken ct)
    {
        var attendance = await entries.AttendanceOfMonthAsync(Guid.Parse(section.Id), month, ct);

        // One stands for all: a rule on attendance goes by the section, and they are of one section.
        return attendance is [var one, ..] && !await caller.MayAsync(http.User, "read", one, ct)
            ? NotAllowed
            : new LoadedForm(MonthForm.Of(profile, section, month, inIt, attendance, plan));
    }

    private async Task<LoadedForm> OfLearnerAsync(OfficialForm form, FormSource source, FormAsk ask, HttpContext http, CancellationToken ct)
    {
        if (ask.Learner is not { } id)
        {
            return Unasked("This form is filled from one learner. Send its id as 'learnerId'.");
        }

        if (await caller.FindReadableAsync(http.User, SchoolTypes.Learner, id, ct) is not { } entry)
        {
            return NotFound;
        }

        if (!await sight.SeesAllAsync([entry], http, ct))
        {
            return NotAllowed;
        }

        if (source.Kind == FormKind.EnrolmentForm)
        {
            return new LoadedForm(EnrolmentForm.Of(SchoolMapper.ToLearner(entry), await sight.AsShownAsync(entry, http, ct)));
        }

        var enrolments = await entries.PointingAtAsync(SchoolTypes.Enrolment, "Learner", id, SchoolEntries.MostPerLearner, ct);
        if (source.Kind is FormKind.SeniorRecord or FormKind.OlderSeniorRecord)
        {
            return new LoadedForm(SeniorRecordForm.Of(
                source.Kind == FormKind.OlderSeniorRecord, await entries.ProfileAsync(ct), SchoolMapper.ToLearner(entry), await entries.EnrolmentsAsync(enrolments, ct),
                await entries.SectionsAsync(enrolments, ct)));
        }

        var years = await SeesGradesAsync(http, ct) ? await YearsOfAsync(enrolments, ct) : null;
        return new LoadedForm(LearnerForm.Of(
            form.Name, await entries.ProfileAsync(ct), SchoolMapper.ToLearner(entry), await entries.EnrolmentsAsync(enrolments, ct),
            await entries.SectionsAsync(enrolments, ct), years));
    }

    private Task<bool> SeesGradesAsync(HttpContext http, CancellationToken ct) => capabilities.HoldsAsync(http.User, SchoolCapabilities.ReadAllGrades, ct);

    private async Task<IReadOnlyDictionary<Guid, EndOfYear>> YearsOfAsync(Content section, CancellationToken ct) =>
        await new CardMaker(session).EndOfYearAsync(await new GradeSheets(session).OfSectionAsync(section, null, ct), ct);

    /// <summary>What each of these enrolments came to, by enrolment. A section is read once for all of them.</summary>
    private async Task<IReadOnlyDictionary<Guid, EndOfYear>> YearsOfAsync(IReadOnlyList<Content> enrolments, CancellationToken ct)
    {
        var (years, asked) = (new Dictionary<Guid, EndOfYear>(), enrolments.Select(e => e.Id).ToHashSet());
        foreach (var section in (await entries.TargetsAsync(enrolments, "Section", ct)).Values)
        {
            foreach (var (enrolment, year) in (await YearsOfAsync(section, ct)).Where(y => asked.Contains(y.Key)))
            {
                years[enrolment] = year;
            }
        }

        return years;
    }

    private async Task<IReadOnlyList<Completer>> CompletersAsync(Section section, IReadOnlyList<SectionMember> members, CancellationToken ct)
    {
        List<SectionMember> staying = [.. members.Where(m => HasStayed(m.Enrolment.Status))];
        var stored = await entries.PointingAtAnyAsync(
            SchoolTypes.Enrolment, "Learner", [.. staying.Select(m => Guid.Parse(m.Learner.Id))], Math.Max(1, staying.Count) * SchoolEntries.MostPerLearner, ct);
        var senior = stored.Zip(await entries.EnrolmentsAsync(stored, ct))
            .Where(e => e.Second.GradeLevel.Value > 10 && e.Second.SchoolYear.StartYear <= section.SchoolYear.StartYear && HasAttended(e.Second.Status)).ToList();
        var ended = await YearsOfAsync([.. senior.Select(e => e.First)], ct);
        var byLearner = senior.Select(e => e.Second).ToLookup(e => e.LearnerId, e => new SeniorYear(
            e.GradeLevel.Value, e.SchoolYear.StartYear, HasStayed(e.Status) && ended.GetValueOrDefault(Guid.Parse(e.Id))?.Outcome == PromotionOutcome.Promoted));
        return [.. staying.Select(m => new Completer(m, [.. byLearner[m.Learner.Id]]))];
    }

    private async Task<LoadedForm> OfLisAsync(FormAsk ask, HttpContext http, CancellationToken ct)
    {
        var list = await lis.LoadAsync(ask.Section, ask.SchoolYear, http, ct);
        return list.Year is null
            ? new LoadedForm(null, list.Status, list.Refusal)
            : new LoadedForm(LisForm.Of(await entries.ProfileAsync(ct), list.Learners));
    }

    public const string NoMonth = "This form is about one month. Send it as 'month', written yyyy-MM.";

    public static bool IsMonth(string? asked, out DateOnly month) =>
        DateOnly.TryParseExact($"{asked}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out month);

    public static LoadedForm Unasked(string why) => new(null, StatusCodes.Status400BadRequest, why);
}
