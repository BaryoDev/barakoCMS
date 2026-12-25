using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>A measuring stays with the learner it was made of, on a day that exists, one a day.</summary>
/// <remarks>Not a uniqueness rule, because core allows those on Public fields only and the day is Sensitive.</remarks>
internal sealed class HealthRecordHook(IDocumentSession session) : SchoolHook
{
    // Two rows of one import are checked before either is stored.
    private readonly HashSet<string> _createdHere = [];

    public override string ContentType => SchoolTypes.HealthRecord;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var (enrolment, day) = (entry.RequiredReference("Enrolment").ToString(), $"{entry.RequiredDate("MeasuredOn"):yyyy-MM-dd}");
        var errors = Moved(context, entry, "Enrolment").ToList();
        await SchoolLock.HoldAsync(session, SchoolLock.HealthKey(entry.RequiredReference("Enrolment")), ct);
        var own = context.EntryId ?? Guid.Empty;
        var held = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.HealthRecord && c.Id != own && c.MatchesSql(
                "d.data -> 'Data' ->> 'Enrolment' = ? AND d.data -> 'Data' ->> 'MeasuredOn' = ?", enrolment, day))
            .AnyAsync(ct);
        if (held || (context.IsCreate && !_createdHere.Add($"{enrolment} {day}")))
        {
            errors.Add("This learner already has a health record of that day. Correct that one.");
        }

        return errors;
    }
}
