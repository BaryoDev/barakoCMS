using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Learners.Search;

/// <summary>POST /api/schools/learners/search. Who may not see every learner finds those they teach or advise in that year.</summary>
internal sealed class Endpoint(IQuerySession session, SchoolCaller caller, SchoolEntries entries, SectionRoster roster, ISensitivityService sensitivity)
    : Endpoint<Request, PaginatedResponse<FoundLearner>>
{
    public override void Configure()
    {
        Post("/api/schools/learners/search");
        Definition.RequireCapability(SchoolCapabilities.SearchLearners);
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        try
        {
            var year = await entries.YearAsync(req.SchoolYear, ct);
            var (seesLrn, seesBirth) = await SeesAsync(ct);
            User.TryGetUserId(out var userId);
            var findsAny = await caller.HoldsAsync(userId, SchoolCapabilities.FindAnyLearner, ct);
            var theirs = findsAny || year is null ? [] : await roster.LearnersOfAsync(userId, year.Id, ct);
            var page = await Matching(req.Text.Trim(), findsAny ? null : theirs, seesLrn).ToPagedResponseAsync(req, ct);
            var enrolments = year is null ? null : await EnrolmentsAsync([.. page.Items.Select(l => l.Id)], year.Id, ct);
            var found = new List<FoundLearner>();
            foreach (var entry in page.Items)
            {
                // A school may have narrowed what a role reads. Such an entry is left out. A teacher reads
                // no learner by role, and gets those they teach or advise.
                if (!findsAny || await caller.MayAsync(User, "read", entry, ct))
                {
                    found.Add(ToFound(entry, enrolments?.GetValueOrDefault(entry.Id), seesLrn, seesBirth));
                }
            }

            await Send.OkAsync(new PaginatedResponse<FoundLearner> { Items = found, Page = page.Page, PageSize = page.PageSize, TotalItems = page.TotalItems }, ct);
        }
        catch (UnreadableRecordException e)
        {
            ThrowError(e.Message, 409);
        }
    }

    private IQueryable<Content> Matching(string text, Guid[]? among, bool seesLrn)
    {
        var learners = session.Query<Content>().Where(c => c.ContentType == SchoolTypes.Learner);
        if (among is not null)
        {
            learners = learners.Where(c => c.Id.IsOneOf(among));
        }

        // For whoever may not see LRNs this is a name nobody has, so the answer says nothing about the number.
        if (seesLrn && text.Length == 12 && text.All(char.IsAsciiDigit))
        {
            learners = learners.Where(c => c.MatchesSql("d.data -> 'Data' ->> 'Lrn' = ?", text));
        }
        else
        {
            foreach (var part in text.Normalize().Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
            {
                learners = learners.Where(c => c.MatchesSql(NameSql.HasPart, part));
            }
        }

        return learners.OrderBySql(NameSql.Sorted + ", d.id");
    }

    private async Task<(bool Lrn, bool Birth)> SeesAsync(CancellationToken ct)
    {
        var type = await session.Query<ContentTypeDefinition>().Where(t => t.Name == SchoolTypes.Learner).SingleOrDefaultAsync(ct);
        async Task<bool> SeesFieldAsync(string name) =>
            type?.Fields.Find(f => f.Name == name) is { } field && await sensitivity.MayReadFieldAsync(SchoolTypes.Learner, field, null, User, ct);
        return (await SeesFieldAsync("Lrn"), await SeesFieldAsync("BirthDate"));
    }

    /// <summary>One enrolment for each learner: the one that counts now, and of others the latest.</summary>
    private async Task<IReadOnlyDictionary<Guid, FoundEnrolment>> EnrolmentsAsync(Guid[] learners, Guid year, CancellationToken ct)
    {
        var found = (await entries.PointingAtAnyAsync(SchoolTypes.Enrolment, "Learner", learners, learners.Length * SchoolEntries.MostPerLearner, ct))
            .Where(e => new EntryReader(e, SchoolTypes.Enrolment).Reference("SchoolYear") == year)
            .ToList();
        var sections = await entries.SectionsAsync(found, ct);
        return (await entries.EnrolmentsAsync(found, ct))
            .GroupBy(e => Guid.Parse(e.LearnerId))
            .ToDictionary(g => g.Key, g => g
                .OrderBy(e => e.Status switch { EnrolmentStatus.Enrolled => 0, EnrolmentStatus.Completed => 1, EnrolmentStatus.Cancelled => 3, _ => 2 })
                .ThenByDescending(e => e.EnrolledOn)
                .Select(e => new FoundEnrolment(e, e.SectionId is null ? null : sections[Guid.Parse(e.SectionId)].Name))
                .First());
    }

    private static FoundLearner ToFound(Content entry, FoundEnrolment? enrolled, bool seesLrn, bool seesBirth)
    {
        var learner = SchoolMapper.ToLearner(entry);
        return new FoundLearner(
            entry.Id, PersonNames.Display(learner), seesLrn ? learner.Lrn : null,
            enrolled is null ? null : Guid.Parse(enrolled.Enrolment.Id), enrolled?.Enrolment.GradeLevel.Value, enrolled?.Section, enrolled?.Enrolment.Status.ToString(),
            seesBirth ? learner.BirthDate : null, seesBirth ? $"Born {learner.BirthDate.InWords()}" : enrolled is null ? null : PlaceOf(enrolled));
    }

    private static string PlaceOf(FoundEnrolment enrolled) =>
        enrolled.Section is { } section ? $"{enrolled.Enrolment.GradeLevel}, {section}" : enrolled.Enrolment.GradeLevel.ToString();

    private sealed record FoundEnrolment(Enrolment Enrolment, string? Section);
}
