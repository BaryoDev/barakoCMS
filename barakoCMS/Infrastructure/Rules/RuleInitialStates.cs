using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Rules;

/// <summary>
/// The state an entry with none stored is read as being in, for each type one evaluation reads,
/// looked up once per type.
/// </summary>
/// <remarks>
/// The definition comes from <c>FirstNamedAsync</c>, the lookup the transition gate and the schedule
/// sweep use, and the one the engine itself reads rules from. An account-owned type is not read
/// here, as it is not read for its rules.
/// </remarks>
internal sealed class RuleInitialStates(IDocumentSession session, ContentTypeDefinition? own = null)
{
    private readonly Dictionary<string, string> _byType = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The initial state of the type, or empty when it declares no lifecycle or is not stored.</summary>
    public async Task<string> ForAsync(string contentType, CancellationToken ct)
    {
        if (_byType.TryGetValue(contentType, out var known)) return known;

        var definition = own is not null && string.Equals(own.Name, contentType, StringComparison.OrdinalIgnoreCase)
            ? own
            : await session.Query<ContentTypeDefinition>().FirstNamedAsync(contentType, ct);
        return _byType[contentType] = definition?.Lifecycle?.InitialState ?? string.Empty;
    }

    /// <summary>
    /// The state the entry being written is in: the one a move leaves, else the stored entry's, else
    /// the initial state of its type when the stored entry was never moved. Null on a create, and
    /// when the type has no initial state to give.
    /// </summary>
    public async Task<string?> CurrentAsync(RuleContext ctx, CancellationToken ct)
    {
        if (ctx.FromState is not null) return ctx.FromState;
        if (ctx.Existing is null) return null;
        if (ctx.Existing.LifecycleState is { } stored) return stored;
        return await ForAsync(ctx.ContentType, ct) is { Length: > 0 } initial ? initial : null;
    }
}
