using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Learners.Record;

/// <summary>GET /api/schools/learners/{id}/record. One learner with every enrolment, oldest year first.</summary>
internal sealed class Endpoint(SchoolReads reads, ISensitivityService sensitivity) : Endpoint<Request, Response>
{
    private const int MostEnrolments = 50;

    public override void Configure()
    {
        Get("/api/schools/learners/{id}/record");
        Definition.RequireCapability(SchoolCapabilities.ReadLearnerRecord);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await reads.FindReadableAsync(User, SchoolTypes.Learner, req.Id, ct) is not { } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            await Send.OkAsync(await ReadAsync(entry, ct), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<Response> ReadAsync(Content entry, CancellationToken ct)
    {
        var learner = SchoolMapper.ToLearner(entry);
        var shown = new Dictionary<string, object>(entry.Data);
        await sensitivity.ApplyAsync(entry, shown, HttpContext, ct);

        return new Response(
            entry.Id,
            shown.ContainsKey("Lrn") ? learner.Lrn : null,
            learner.LastName,
            learner.FirstName,
            learner.MiddleName,
            learner.NameExtension,
            learner.Sex.ToString(),
            shown.ContainsKey("BirthDate") ? learner.BirthDate : null,
            await EnrolmentsAsync(entry.Id, ct));
    }

    private async Task<IReadOnlyList<EnrolmentRow>> EnrolmentsAsync(Guid learner, CancellationToken ct)
    {
        var entries = await reads.PointingAtAsync(SchoolTypes.Enrolment, "Learner", learner, MostEnrolments, ct);
        var years = await reads.TargetsAsync(entries, "SchoolYear", ct);
        var sections = await reads.SectionsAsync(entries, ct);
        return
        [
            .. entries
                .Select(e => SchoolMapper.ToEnrolment(e, years[new EntryReader(e, SchoolTypes.Enrolment).RequiredReference("SchoolYear")]))
                .OrderBy(e => e.SchoolYear.StartYear)
                .Select(e => new EnrolmentRow(
                    Guid.Parse(e.Id), e.SchoolYear.ToString(), e.GradeLevel.Value,
                    e.SectionId is null ? null : sections[Guid.Parse(e.SectionId)].Name,
                    e.Status.ToString(), e.EnrolledOn, e.LeftOn)),
        ];
    }
}
