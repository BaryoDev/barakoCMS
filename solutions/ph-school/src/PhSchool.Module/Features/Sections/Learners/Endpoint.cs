using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Forms;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Sections.Learners;

/// <summary>GET /api/schools/sections/{id}/learners. Who is in a section, for its adviser and for who may read every section.</summary>
internal sealed class Endpoint(SchoolCaller caller, SectionRoster roster) : Endpoint<Request, PaginatedResponse<SectionLearner>>
{
    public override void Configure()
    {
        Get("/api/schools/sections/{id}/learners");
        Definition.RequireCapability(SchoolCapabilities.ReadClassList);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            if (await caller.FindReadableAsync(User, SchoolTypes.Section, req.Id, ct) is not { } section || !await MayListAsync(section, ct))
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            var members = await roster.OfAsync(section.Id, ct);
            await Send.OkAsync(new PaginatedResponse<SectionLearner>
            {
                Items = [.. members.Skip(req.Skip).Take(req.Take).Select(ToRow)],
                Page = req.Page,
                PageSize = req.PageSize,
                TotalItems = members.Count,
            }, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<bool> MayListAsync(Content section, CancellationToken ct) =>
        User.TryGetUserId(out var userId)
        && (new EntryReader(section, SchoolTypes.Section).Reference("Adviser") == userId
            || await caller.HoldsAsync(userId, SchoolCapabilities.ReadAnySectionList, ct));

    private static SectionLearner ToRow(SectionMember m) => new(
        Guid.Parse(m.Enrolment.Id), Guid.Parse(m.Learner.Id), m.Learner.LastName, m.Learner.FirstName, m.Learner.MiddleName, m.Learner.NameExtension,
        m.Learner.Sex.ToString(), m.Enrolment.Status.ToString(), PersonNames.Display(m.Learner), m.Enrolment.EnrolledOn, m.Enrolment.LeftOn);
}
