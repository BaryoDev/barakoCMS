using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.Forms;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Sections.Grades;

/// <summary>GET /api/schools/sections/{id}/grades. Every learning area of a section, for its adviser and for who may read all grades.</summary>
internal sealed class Endpoint(GradeAccess access, GradeSheets sheets) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/sections/{id}/grades");
        Definition.RequireCapability(SchoolCapabilities.ReadGrades);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await access.FindSectionAsync(User, req.Id, ct) is not { } section)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var sheet = await sheets.OfSectionAsync(section, null, ct);
            var terms = sheet.Terms.Where(t => req.TermId is null || t.Id == req.TermId).ToList();
            if (terms.Count == 0)
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            await Send.OkAsync(Answer(sheet, terms, withYearEnd: req.TermId is null && sheet.Policy.IsGiven && !sheet.IsDescriptive), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private static Response Answer(GradeSheet sheet, List<SheetTerm> terms, bool withYearEnd) => new(
        sheet.SectionId, sheet.Section.Name, sheet.Section.GradeLevel.Value, sheet.Section.SchoolYear.ToString(),
        [.. sheet.AdoptionRecorded ? [] : new[] { GradeSheet.NoAdoption }, .. sheet.Policy.Reasons],
        [.. sheet.Classes.Select(c => new AreaLocks(c.Id, c.Area, c.Whole, c.TeacherName, [.. terms.Select(t => TermLockAnswer.From(t, sheet.StateOf(c.Id, t.Id)))]))],
        [.. sheet.Members.Concat(sheet.Moved).Select(m => Learner(sheet, terms, m, withYearEnd && !m.Moved))]);

    private static SectionLearner Learner(GradeSheet sheet, List<SheetTerm> terms, SectionMember member, bool withYearEnd)
    {
        var enrolment = Guid.Parse(member.Enrolment.Id);
        var areas = member.Moved ? sheet.Classes : sheet.Classes.Concat(sheet.NotTaughtHere(enrolment));
        return new SectionLearner(
            enrolment, PersonNames.Display(member.Learner), member.Standing, member.GoneOn,
            [.. from taught in areas from term in terms select Grade(taught, term, member.Moved ? sheet.OfClass(taught, enrolment, term) : sheet.TermOf(taught, enrolment, term))],
            withYearEnd ? YearEnd(sheet.YearEndOf(enrolment)) : null);
    }

    private static AreaTermGrade Grade(SheetClass taught, SheetTerm term, TermOutcome outcome) => new(
        taught.Id, taught.Area, term.Number, outcome.State.ToString(), outcome.Mark.Grade, outcome.Reasons,
        outcome.Rating is { } rating ? new RatingAnswer(rating.Code, rating.Narrative) : null,
        outcome.From is { } from ? EarlierClass.From(from) : null, outcome.NeedsDecision);

    private static YearEndAnswer YearEnd(YearEnd year) => new(
        [
            .. year.Areas.Select(a => a.Final.IsGiven
                ? new FinalAnswer(a.Area, a.Counts, a.Final.Value.Grade, a.Final.Value.Passed, [], OpenAnswer.From(a.Final.Value.OtherReadings))
                : new FinalAnswer(a.Area, a.Counts, null, null, a.Final.Reasons, [])),
        ],
        year.Average.IsGiven ? year.Average.Value.Average : null, year.Average.Reasons,
        year.Average.IsGiven ? OpenAnswer.From(year.Average.Value.OtherReadings) : []);
}
