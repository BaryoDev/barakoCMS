using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Enrolments.List;

/// <summary>GET /api/schools/enrolments. Everybody of a school year with their status, for who may find any learner.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, EnrolmentList list) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/enrolments");
        Definition.RequireCapability(SchoolCapabilities.FindAnyLearner);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            if (await entries.YearAsync(req.SchoolYear, ct) is not { } year)
            {
                await Send.NotFoundAsync(ct);
                return;
            }

            var counts = await list.CountsAsync(year.Id, ct);
            var sections = await entries.PointingAtAsync(SchoolTypes.Section, "SchoolYear", year.Id, SchoolEntries.MostInASchool, ct);
            await Send.OkAsync(new Response
            {
                Items = await RowsAsync(await list.PageAsync(year.Id, req.Only, req.Skip, req.Take, ct), sections, ct),
                Page = req.Page,
                PageSize = req.PageSize,
                TotalItems = counts.Where(c => req.Only is null || c.Status == req.Only).Sum(c => c.Count),
                Counts = [.. Enum.GetValues<EnrolmentStatus>().Select(s => new StatusCount(s.ToString(), counts.Where(c => c.Status == s).Sum(c => c.Count)))],
                Sections =
                [
                    .. sections.Select(s => new EntryReader(s, SchoolTypes.Section))
                        .Select(s => new SectionCount(
                            s.EntryId, s.RequiredText("Name"), s.RequiredGradeLevel("GradeLevel").Value,
                            counts.Where(c => c.Status == EnrolmentStatus.Enrolled && c.Section == s.EntryId).Sum(c => c.Count)))
                        .OrderBy(s => s.GradeLevel).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.SectionId),
                ],
            }, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<List<EnrolmentRow>> RowsAsync(IReadOnlyList<Guid> page, IReadOnlyList<Content> sections, CancellationToken ct)
    {
        var found = await entries.LoadAsync(page, ct);
        var enrolments = page.Where(found.ContainsKey).Select(id => found[id]).ToList();
        var learners = await entries.TargetsAsync(enrolments, "Learner", ct);
        var names = sections.ToDictionary(s => s.Id, s => new EntryReader(s, SchoolTypes.Section).RequiredText("Name"));
        var rows = new List<EnrolmentRow>();
        foreach (var enrolment in await entries.EnrolmentsAsync(enrolments, ct))
        {
            var learner = learners[Guid.Parse(enrolment.LearnerId)];
            // As in the search: a school may have narrowed what a role reads.
            if (await caller.MayAsync(User, "read", learner, ct))
            {
                Guid? section = enrolment.SectionId is { } id ? Guid.Parse(id) : null;
                rows.Add(new EnrolmentRow(
                    Guid.Parse(enrolment.Id), learner.Id, PersonNames.Display(SchoolMapper.ToLearner(learner)), enrolment.GradeLevel.Value,
                    section, section is { } known ? names.GetValueOrDefault(known) : null, enrolment.Status.ToString()));
            }
        }

        return rows;
    }
}
