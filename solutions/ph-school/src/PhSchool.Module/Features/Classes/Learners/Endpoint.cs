using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Classes.Learners;

/// <summary>
/// GET /api/schools/classes/{id}/learners. Who is in a class, by name. A learner who left stays on the
/// list with that status, since their scores are still in the record.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries reads) : Endpoint<Request, PaginatedResponse<ClassLearner>>
{
    private static readonly EnrolmentStatus[] OnTheList =
        [EnrolmentStatus.Enrolled, EnrolmentStatus.Completed, EnrolmentStatus.TransferredOut, EnrolmentStatus.Dropped];

    public override void Configure()
    {
        Get("/api/schools/classes/{id}/learners");
        Definition.RequireCapability(SchoolCapabilities.ReadClassList);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await caller.FindReadableAsync(User, SchoolTypes.Class, req.Id, ct) is not { } entry)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var rows = await RowsAsync(entry, ct);
            await Send.OkAsync(new PaginatedResponse<ClassLearner>
            {
                Items = [.. rows.Skip(req.Skip).Take(req.Take)],
                Page = req.Page,
                PageSize = req.PageSize,
                TotalItems = rows.Count,
            }, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<IReadOnlyList<ClassLearner>> RowsAsync(Content entry, CancellationToken ct)
    {
        var section = new EntryReader(entry, SchoolTypes.Class).RequiredReference("Section");
        var entries = await reads.PointingAtAsync(SchoolTypes.Enrolment, "Section", section, SchoolEntries.MostInASection, ct);
        var learners = await reads.TargetsAsync(entries, "Learner", ct);

        return
        [
            .. (await reads.EnrolmentsAsync(entries, ct))
                .Where(e => OnTheList.Contains(e.Status))
                .Select(e => (Enrolment: e, Learner: SchoolMapper.ToLearner(learners[Guid.Parse(e.LearnerId)])))
                .OrderBy(r => r.Learner.LastName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Learner.FirstName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Enrolment.Id, StringComparer.Ordinal)
                .Select(r => new ClassLearner(
                    Guid.Parse(r.Enrolment.Id), Guid.Parse(r.Learner.Id), r.Learner.LastName, r.Learner.FirstName,
                    r.Learner.MiddleName, r.Learner.NameExtension, r.Learner.Sex.ToString(), r.Enrolment.Status.ToString(),
                    PersonNames.Display(r.Learner))),
        ];
    }
}
