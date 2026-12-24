using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Classes.Grades;

/// <summary>GET /api/schools/classes/{id}/grades. The term grades of a class, worked out now from its scores, with every step.</summary>
internal sealed class Endpoint(GradeAccess access, GradeSheets sheets, IQuerySession session) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/classes/{id}/grades");
        Definition.RequireCapability(SchoolCapabilities.ReadGrades);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await access.FindClassAsync(User, req.Id, ct) is not { } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var section = await session.LoadAsync<Content>(new EntryReader(entry, SchoolTypes.Class).RequiredReference("Section"), ct);
            var sheet = await sheets.OfSectionAsync(section!, entry.Id, ct);
            var terms = sheet.Terms.Where(t => req.TermId is null || t.Id == req.TermId).ToList();
            if (terms.Count == 0)
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            await Send.OkAsync(Answer(sheet, sheet.Classes.Single(), terms), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private static Response Answer(GradeSheet sheet, SheetClass taught, List<SheetTerm> terms) => new(
        taught.Id, taught.Area, taught.Whole, taught.Group?.ToString(), sheet.Section.Name, sheet.Section.GradeLevel.Value, sheet.Section.SchoolYear.ToString(),
        sheet.AdoptionRecorded ? [] : [GradeSheet.NoAdoption],
        sheet.IsDescriptive ? [.. sheet.Policy.Value.Descriptive!.Ratings.Value.Select(r => new RatingChoice(r.Code, r.English))] : null,
        [.. terms.Select(t => TermLockAnswer.From(t, sheet.StateOf(taught.Id, t.Id)))],
        [.. sheet.Members.Concat(sheet.Moved).Select(m => ToRow(sheet, taught, terms, m))]);

    private static LearnerGrades ToRow(GradeSheet sheet, SheetClass taught, List<SheetTerm> terms, SectionMember member)
    {
        var id = Guid.Parse(member.Enrolment.Id);
        return new LearnerGrades(
            id, PersonNames.Display(member.Learner), member.Standing, member.GoneOn,
            [.. terms.Select(t => GradeAnswer.From(t, member.Moved ? sheet.OfClass(taught, id, t) : sheet.TermOf(taught, id, t), EntryOf(sheet, taught, t.Id, id)))],
            member.Moved ? sheet.YearEndRatings.GetValueOrDefault((taught.Id, id)) : sheet.YearEndRatingOf(taught, id), EntryOf(sheet, taught, null, id),
            [.. terms.SelectMany(t => sheet.EarlierIn(taught, id, t).Select(e => EarlierScores.From(sheet, e, t)))]);
    }

    private static Guid? EntryOf(GradeSheet sheet, SheetClass taught, Guid? term, Guid enrolment) =>
        sheet.RatingEntries.TryGetValue((taught.Id, term, enrolment), out var id) ? id : null;
}
