using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Classes.Learners;

/// <summary>
/// GET /api/schools/classes/{id}/learners. Who is in a class, by name. A learner who left stays on the
/// list with that status, since their scores are still in the record.
/// </summary>
internal sealed class Endpoint(SchoolCaller caller, SectionRoster roster) : Endpoint<Request, PaginatedResponse<ClassLearner>>
{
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

    private async Task<IReadOnlyList<ClassLearner>> RowsAsync(Content entry, CancellationToken ct) =>
    [
        .. (await roster.OfAsync(new EntryReader(entry, SchoolTypes.Class).RequiredReference("Section"), ct)).Select(r => new ClassLearner(
            Guid.Parse(r.Enrolment.Id), Guid.Parse(r.Learner.Id), r.Learner.LastName, r.Learner.FirstName,
            r.Learner.MiddleName, r.Learner.NameExtension, r.Learner.Sex.ToString(), r.Enrolment.Status.ToString(),
            PersonNames.Display(r.Learner))),
    ];
}
