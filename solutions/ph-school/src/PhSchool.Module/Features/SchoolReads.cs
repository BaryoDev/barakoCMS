using System.Security.Claims;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features;

/// <summary>Loads entries for the read endpoints, in the school of the request.</summary>
internal sealed class SchoolReads(IQuerySession session, IPermissionResolver permissions)
{
    /// <summary>The entry, or null when there is none of that type here or the caller's read rules do not grant it.</summary>
    public async Task<Content?> FindReadableAsync(ClaimsPrincipal caller, string type, Guid id, CancellationToken ct)
    {
        var entry = await session.LoadAsync<Content>(id, ct);
        if (entry?.ContentType != type || !caller.TryGetUserId(out var userId))
        {
            return null;
        }

        var user = await session.LoadAsync<User>(userId, ct);
        return user is not null && await permissions.CanPerformActionAsync(user, type, "read", entry, ct) ? entry : null;
    }

    /// <summary>The entries of a type whose reference field holds an id. One more than the bound is refused, not cut short.</summary>
    public async Task<IReadOnlyList<Content>> PointingAtAsync(string type, string field, Guid id, int atMost, CancellationToken ct)
    {
        var found = await session.Query<Content>()
            .Where(c => c.ContentType == type && c.MatchesSql("d.data -> 'Data' ->> ? = ?", field, id.ToString()))
            .OrderBy(c => c.Id)
            .Take(atMost + 1)
            .ToListAsync(ct);
        return found.Count <= atMost ? found : throw new UnreadableRecordException($"More than {atMost} {type} entries were found, so the answer would be incomplete.");
    }

    /// <summary>The entries a field of each entry points at. One that is gone is an error naming the entry that points at it.</summary>
    public async Task<IReadOnlyDictionary<Guid, Content>> TargetsAsync(IEnumerable<Content> entries, string field, CancellationToken ct)
    {
        var wanted = entries
            .Select(e => (From: new EntryReader(e, e.ContentType), Id: new EntryReader(e, e.ContentType).Reference(field)))
            .Where(w => w.Id is not null)
            .ToList();
        var found = (await session.LoadManyAsync<Content>(ct, wanted.Select(w => w.Id!.Value).Distinct().ToArray())).ToDictionary(c => c.Id);
        return wanted.FirstOrDefault(w => !found.ContainsKey(w.Id!.Value)) is { From: { } from }
            ? throw from.Unreadable(field, "points at no entry of this school")
            : found;
    }

    public async Task<IReadOnlyDictionary<Guid, Rules.Model.Section>> SectionsAsync(IEnumerable<Content> enrolments, CancellationToken ct)
    {
        var sections = await TargetsAsync(enrolments, "Section", ct);
        var years = await TargetsAsync(sections.Values, "SchoolYear", ct);
        return sections.ToDictionary(
            s => s.Key,
            s => SchoolMapper.ToSection(s.Value, years[new EntryReader(s.Value, SchoolTypes.Section).RequiredReference("SchoolYear")]));
    }
}
