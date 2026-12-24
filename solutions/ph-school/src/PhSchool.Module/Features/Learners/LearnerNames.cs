using System.Security.Claims;
using System.Text.RegularExpressions;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Learners;

/// <summary>Whose a record is, by name, for a caller who may read the learner.</summary>
internal sealed partial class LearnerNames(IQuerySession session, SchoolCaller caller)
{
    /// <param name="user">Who asks.</param>
    /// <param name="ids">Learners or enrolments.</param>
    /// <param name="ct">Stops the read.</param>
    /// <returns>A name for each id that is one here and that the caller may read.</returns>
    public async Task<IReadOnlyDictionary<Guid, string>> OfAsync(ClaimsPrincipal user, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var found = await session.LoadManyAsync<Content>(ct, ids.Distinct().ToArray());
        var learnerOf = found.Where(c => c.ContentType == SchoolTypes.Enrolment)
            .ToDictionary(e => e.Id, e => new EntryReader(e, SchoolTypes.Enrolment).RequiredReference("Learner"));
        var learners = found.Concat(await session.LoadManyAsync<Content>(ct, learnerOf.Values.Distinct().ToArray()))
            .Where(c => c.ContentType == SchoolTypes.Learner).DistinctBy(c => c.Id);
        var names = new Dictionary<Guid, string>();
        foreach (var learner in learners)
        {
            if (await caller.MayAsync(user, "read", learner, ct))
            {
                names[learner.Id] = PersonNames.Display(SchoolMapper.ToLearner(learner));
            }
        }

        foreach (var (enrolment, learner) in learnerOf)
        {
            if (names.TryGetValue(learner, out var name))
            {
                names[enrolment] = name;
            }
        }

        return names;
    }

    /// <summary>The sentences with a name in the place of "Enrolment" and its id.</summary>
    public async Task<IReadOnlyList<string>> InWordsAsync(ClaimsPrincipal user, IReadOnlyList<string> sentences, CancellationToken ct)
    {
        var names = await OfAsync(user, sentences.SelectMany(s => Mention().Matches(s)).Select(IdOf), ct);
        return [.. sentences.Select(s => Mention().Replace(s, m => names.GetValueOrDefault(IdOf(m)) ?? m.Value))];
    }

    private static Guid IdOf(Match mention) => Guid.Parse(mention.Groups[1].Value);

    [GeneratedRegex("Enrolment ([0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})")]
    private static partial Regex Mention();
}
