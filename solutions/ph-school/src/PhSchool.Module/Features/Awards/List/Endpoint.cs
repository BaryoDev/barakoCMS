using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Awards.List;

/// <summary>GET /api/schools/awards?schoolYear=2027&amp;gradeLevel=7. Who gets an academic award in one grade level, and on whom nobody can decide yet.</summary>
internal sealed class Endpoint(SchoolCaller caller, SchoolEntries entries, GradeSheets sheets, CardMaker cards) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Get("/api/schools/awards");
        Definition.RequireCapability(SchoolCapabilities.ReadAwards);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await entries.YearAsync(req.SchoolYear, ct) is not { } year || !await caller.MayAsync(User, "read", year, ct))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        try
        {
            var loaded = new List<GradeSheet>();
            foreach (var section in await SectionsAsync(year.Id, req.GradeLevel, ct))
            {
                loaded.Add(await sheets.OfSectionAsync(section, null, ct));
            }

            Guid[] enrolments = [.. loaded.SelectMany(s => s.Members).Select(m => Guid.Parse(m.Enrolment.Id))];
            var cleared = (await entries.PointingAtAnyAsync(SchoolTypes.AwardClearance, "Enrolment", enrolments, SchoolEntries.MostInASchool, ct))
                .Select(c => new EntryReader(c, SchoolTypes.AwardClearance))
                .ToDictionary(c => c.RequiredReference("Enrolment"), c => c.RequiredYesNo("HasDerogatoryRecord"));
            var (policy, recorded, _) = await sheets.PolicyAsync(year.Id, SchoolMapper.ToSchoolYear(year), new(req.GradeLevel), ct);
            var results = new Dictionary<Guid, YearResult>();
            foreach (var sheet in loaded.Where(s => s.Policy.IsGiven && !s.IsDescriptive))
            {
                (await cards.ResultsAsync(sheet, ct)).ToList().ForEach(r => results[r.Key] = r.Value);
            }

            await Send.OkAsync(new AwardRound(loaded, policy, cleared, results).Answer($"{req.SchoolYear}-{req.SchoolYear + 1}", req.GradeLevel, recorded ? [] : [GradeSheet.NoAdoption]), ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private async Task<IReadOnlyList<Content>> SectionsAsync(Guid year, int gradeLevel, CancellationToken ct) =>
    [
        .. (await entries.PointingAtAsync(SchoolTypes.Section, "SchoolYear", year, SchoolEntries.MostInASchool, ct))
            .Where(s => new EntryReader(s, SchoolTypes.Section).RequiredGradeLevel("GradeLevel").Value == gradeLevel),
    ];
}
