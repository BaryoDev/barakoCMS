using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Tuition.Increase;

/// <summary>
/// GET /api/schools/tuition-increase?schoolYear=2027. The consultation held for a tuition increase, what it
/// brought in and what it was used for, which RA 12327 Sec. 4 asks a school to keep. It blocks nothing.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, TimeProvider clock) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/tuition-increase");
        Definition.RequireCapability(SchoolCapabilities.ReadAssistance);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (!await MayReadAsync(ct) || await entries.YearAsync(req.SchoolYear, ct) is not { } year)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var schoolYear = SchoolMapper.ToSchoolYear(year);
            var increase = (await entries.PointingAtAsync(SchoolTypes.TuitionIncrease, "SchoolYear", year.Id, 1, ct)).SingleOrDefault();
            await Send.OkAsync(
                increase is null
                    ? IncreaseReport.None(schoolYear)
                    : IncreaseReport.Of(
                        schoolYear,
                        increase,
                        await entries.PointingAtAsync(SchoolTypes.TuitionIncreaseUse, "Increase", increase.Id, SchoolEntries.MostInASection, ct),
                        clock.Today()),
                ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<bool> MayReadAsync(CancellationToken ct) =>
        await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.TuitionIncrease }, ct)
        && await caller.MayAsync(User, "read", new Content { ContentType = SchoolTypes.TuitionIncreaseUse }, ct);
}
