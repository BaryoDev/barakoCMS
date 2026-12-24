using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.ReportCards.Draft;

/// <summary>GET /api/schools/enrolments/{id}/report-card. What a card issued now would print, for a last look before it goes out.</summary>
internal sealed class Endpoint(GradeAccess access, CardMaker cards) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/enrolments/{id}/report-card");
        Definition.RequireCapability(SchoolCapabilities.ReadGrades);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await access.FindEnrolmentAsync(User, req.Id, ct) is not { } enrolment)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var made = await cards.MakeAsync(enrolment, req.ThroughTerm, null, ct);
            await Send.OkAsync(
                new Response(req.Id, made.Card.IsGiven ? CardAnswer.From(IssuedCard.From(made.Card.Value)) : null, made.Card.Reasons, made.ForStaff), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
