using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>One learner per learner reference number in a school.</summary>
/// <remarks>
/// Not a uniqueness rule, because core allows those on Public fields only and the number is Sensitive.
/// What such a rule would give away, that some learner holds the number sent, is told here only to a
/// caller who may read the number: core drops the field from anyone else's write before this runs.
/// </remarks>
internal sealed class LearnerNumberHook(IDocumentSession session) : SchoolHook
{
    // Two rows of one import are checked before either is stored, so the database cannot tell them apart.
    private readonly HashSet<string> _createdHere = [];

    public override string ContentType => SchoolTypes.Learner;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (entry.Text("Lrn") is not { } lrn)
        {
            return [];
        }

        await SchoolLock.HoldAsync(session, SchoolLock.LearnerNumberKey(lrn), ct);
        var own = context.EntryId ?? Guid.Empty;
        var held = await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.Learner && c.Id != own && c.MatchesSql("d.data -> 'Data' ->> 'Lrn' = ?", lrn))
            .AnyAsync(ct);
        var refused = held || (context.IsCreate && !_createdHere.Add(lrn));
        return refused ? ["Another learner in this school already has this LRN."] : [];
    }
}
