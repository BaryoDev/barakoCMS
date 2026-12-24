using barakoCMS.Infrastructure.Auth;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Learners.Health;

/// <summary>GET /api/schools/learners/{id}/health. The weighings and measurings of one learner, oldest first. The only way to read them.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries reads) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/learners/{id}/health");
        Definition.RequireCapability(SchoolCapabilities.ReadHealthRecords);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        if (await caller.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var years = (await reads.EnrolmentsOfAsync(req.Id, ct)).ToDictionary(e => Guid.Parse(e.Id), e => e.SchoolYear.ToString());
            await Send.OkAsync(
                new Response(
                    req.Id,
                    [
                        .. (await reads.HealthRecordsAsync(years.Keys, ct))
                            .Select(r => new Measuring(r.Id, r.Enrolment, years[r.Enrolment], r.MeasuredOn, r.WeightKg, r.HeightCm, r.Remarks)),
                    ]),
                ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }
}
