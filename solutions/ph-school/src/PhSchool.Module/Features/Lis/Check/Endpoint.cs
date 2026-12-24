using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.Forms;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Forms.Lis;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Lis.Check;

/// <summary>
/// GET /api/schools/lis/check?sectionId= or ?schoolYear=. What to put right before somebody types the learners in the
/// LIS. It never signs in to the LIS and sends nothing there.
/// </summary>
internal sealed class Endpoint(LisList list) : Endpoint<Request, Response>
{
    private const string Note =
        "The check knows only what the guides of DepEd say, so the LIS can still refuse a learner it did not mention. Learners who left are not in the list, and only the first guardian of each is read.";

    public override void Configure()
    {
        Get("/api/schools/lis/check");
        Definition.RequireCapability(SchoolCapabilities.FillOfficialForms);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        LoadedList loaded;
        try
        {
            loaded = await list.LoadAsync(req.SectionId, req.SchoolYear, HttpContext, ct);
        }
        catch (UnreadableRecordException e)
        {
            loaded = LoadedList.Refuse(StatusCodes.Status409Conflict, e.Message);
        }

        if (loaded.Refusal is { } why)
        {
            ThrowError(why, loaded.Status);
        }

        if (loaded.Year is not { } year)
        {
            await Send.StatusCodeAsync(loaded.Status, ct);
            return;
        }

        var found = LisReadiness.Check([.. loaded.Learners.Select(l => l.ToLis())], year);
        var errors = found.Count(f => f.Severity == LisSeverity.Error);
        await Send.OkAsync(
            new Response(
                year.ToString(), loaded.Learners.Count, errors, found.Count - errors, Note,
                [.. found.Skip(req.Skip).Take(req.Take).Select(f => ToFinding(f, loaded.Learners))], req.Page, req.PageSize, found.Count),
            ct);
    }

    private static Finding ToFinding(LisFinding found, IReadOnlyList<LisEntry> learners) => new(
        found.Code, found.Severity.ToString(), At(found.Place, learners), found.Problem, found.Action, RuleReference.From(found.Source)!,
        [.. found.Others.Select(o => At(o, learners))]);

    private static Listed At(int place, IReadOnlyList<LisEntry> learners)
    {
        var entry = learners[place - 1];
        return new Listed(
            place, Guid.Parse(entry.Learner.Id), Guid.Parse(entry.Enrolment.Id), PersonNames.Display(entry.Learner), entry.Enrolment.GradeLevel.ToString(), entry.Section?.Name);
    }
}
