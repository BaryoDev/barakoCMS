using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Install;

/// <summary>What an install did, in words a person can check. Nothing was stored when <c>Refused</c> has an entry.</summary>
internal sealed record InstallReport(
    IReadOnlyList<string> Created,
    IReadOnlyList<string> FieldsAdded,
    IReadOnlyList<string> AlreadyThere,
    IReadOnlyList<string> LeftAsIs,
    IReadOnlyList<string> Refused)
{
    /// <summary>Rules of an earlier version that this module now checks itself, so they are off the type.</summary>
    public IReadOnlyList<string> RulesTakenOver { get; init; } = [];

    /// <summary>Terms locked by an earlier version, whose grades are kept from now on.</summary>
    public KeptAtUpdate Grades { get; init; } = KeptAtUpdate.Nothing;

    public bool HasChanges => Created.Count + FieldsAdded.Count + RulesTakenOver.Count + Grades.Kept.Count > 0;
}

/// <summary>
/// Adds the content types, fields and status steps this version needs and a school does not have yet. It never
/// removes or changes what is stored, but for a field that this version had to make optional and a rule of this
/// module's own that <c>UniqueEntries</c> now checks, which would make every save slow if it stayed. Any other
/// difference is reported and left alone.
/// </summary>
internal sealed class SchoolInstaller(IDocumentSession session, IContentSourcingPolicy sourcing, OldLocks oldLocks)
{
    /// <summary>Stages the additions. The caller commits them.</summary>
    public async Task<InstallReport> StageAsync(CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"phschool:install:{session.TenantId}");

        var wanted = SchoolTypeDefinitions.All();
        var names = wanted.Select(t => t.Name).ToArray();
        var stored = await session.Query<ContentTypeDefinition>().Where(t => t.Name.ToLower().IsOneOf(names)).ToListAsync(ct);
        var pairs = wanted
            .Select(w => (Wanted: w, Stored: stored.FirstOrDefault(s => string.Equals(s.Name, w.Name, StringComparison.OrdinalIgnoreCase))))
            .ToList();

        var refused = new List<string>();
        foreach (var (type, held) in pairs)
        {
            if (await sourcing.IsEventSourcedAsync(type.Name, ct))
            {
                refused.Add($"'{type.Name}' was created here before as an event sourced type, which cannot hold school records.");
            }

            refused.AddRange(held is null ? [] : TypeDifferences.Clashes(held, type));
        }

        if (refused.Count > 0)
        {
            return new InstallReport([], [], [.. stored.Select(t => t.Name)], [], refused);
        }

        foreach (var (type, _) in pairs.Where(p => p.Stored is null))
        {
            session.Store(type);
            await sourcing.DecideAsync(type.Name, eventSourced: false, ct);
        }

        var added = new List<string>();
        List<string> taken = [.. pairs.Where(p => p.Stored is not null).SelectMany(p => TakeOverRules(p.Stored!))];
        foreach (var (type, held) in pairs.Where(p => p.Stored is not null))
        {
            added.AddRange(await AddFieldsAsync(held!, type, ct));
        }

        return new InstallReport(
            [.. pairs.Where(p => p.Stored is null).Select(p => p.Wanted.Name)],
            added,
            [.. stored.Select(t => t.Name)],
            [.. pairs.Where(p => p.Stored is not null).SelectMany(p => TypeDifferences.LeftAsIs(p.Stored!, p.Wanted))],
            [])
        {
            RulesTakenOver = taken,
            Grades = await oldLocks.StageAsync(ct),
        };
    }

    private IEnumerable<string> TakeOverRules(ContentTypeDefinition stored)
    {
        var ours = SchoolTypeDefinitions.CheckedHere.GetValueOrDefault(stored.Name, []);
        var taken = (stored.Uniqueness ?? []).Where(s => ours.Any(o => TypeDifferences.SameRule(s, o))).ToList();
        if (taken.Count == 0)
        {
            return [];
        }

        stored.Uniqueness = stored.Uniqueness!.Count == taken.Count ? null : [.. stored.Uniqueness.Except(taken)];
        stored.UpdatedAt = DateTime.UtcNow;
        session.Store(stored);
        return taken.Select(r => $"{stored.Name}: one entry for each {string.Join(", ", r.Fields)}");
    }

    private async Task<IReadOnlyList<string>> AddFieldsAsync(ContentTypeDefinition stored, ContentTypeDefinition wanted, CancellationToken ct)
    {
        var missing = wanted.Fields.Where(f => stored.Fields.All(s => s.Name != f.Name)).ToList();
        var steps = MissingSteps(stored, wanted);
        var loosened = stored.Fields.Where(f => f.IsRequired && SchoolTypeDefinitions.NoLongerRequired(stored.Name, f.Name)).ToList();
        if (missing.Count + steps.Count + loosened.Count == 0)
        {
            return [];
        }

        var hasEntries = missing.Exists(f => f.IsRequired)
            && await session.Query<Content>().AnyAsync(c => c.ContentType == stored.Name, ct);
        var said = new List<string>();
        foreach (var field in missing)
        {
            // Required would make every entry already stored impossible to save again.
            var relaxed = field.IsRequired && hasEntries;
            field.IsRequired = field.IsRequired && !relaxed;
            stored.Fields.Add(field);
            said.Add($"{stored.Name}.{field.Name}{(relaxed ? " (optional, because there are entries without it)" : string.Empty)}");
        }

        foreach (var step in steps)
        {
            stored.Lifecycle!.Transitions.Add(step);
            said.Add($"{stored.Name} step {step.Name}");
        }

        foreach (var field in loosened)
        {
            field.IsRequired = false;
            said.Add($"{stored.Name}.{field.Name} (optional now)");
        }

        stored.UpdatedAt = DateTime.UtcNow;
        session.Store(stored);
        return said;
    }

    /// <summary>Steps with a name the type does not have, between states it does.</summary>
    private static List<StateTransition> MissingSteps(ContentTypeDefinition stored, ContentTypeDefinition wanted) =>
        stored.Lifecycle is { } held
            ? [.. (wanted.Lifecycle?.Transitions ?? []).Where(w => held.Transitions.All(t => t.Name != w.Name) && held.States.Contains(w.From) && held.States.Contains(w.To))]
            : [];
}
