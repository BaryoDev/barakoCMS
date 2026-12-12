using System.Security.Claims;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentValidation.Results;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>What the create, the update and the delete share.</summary>
internal static class ScreenSave
{
    public const string PersonOnlyMessage =
        "A screen is saved by a signed-in person, since what its roles may read is judged against a stored user.";

    public const string QueriesMessage =
        "Saving a dashboard needs the 'manage_queries' capability too, since a tile names a saved query.";

    /// <summary>
    /// A dashboard's check, made before the screens lock is taken. It only reads, and it is the costly part of a save (one plan for
    /// each role and query), so the lock is held for the writes and not for it. Null for a list or form, whose check is cheap
    /// and runs after the lock and the slug and count checks, in the order it always did.
    /// </summary>
    public static async Task<ScreenChecked?> CheckBeforeLockAsync(ScreenRules rules, ScreenBody body, User person, CancellationToken ct) =>
        body.Kind == ScreenKinds.Dashboard ? await rules.CheckAsync(body, person, ct) : null;

    /// <summary>Whether the save is of a dashboard by a caller who does not hold <c>manage_queries</c>.</summary>
    public static async Task<bool> LacksQueriesAsync(HttpContext http, string? kind, CancellationToken ct) =>
        string.Equals(kind, ScreenKinds.Dashboard, StringComparison.Ordinal)
        && !await CapabilityGateProcessor.HoldsAsync(http, ScreenGates.Queries, ct);

    /// <summary>The stored user behind the caller, or null for a principal key or a station.</summary>
    public static async Task<User?> PersonAsync(IQuerySession session, ClaimsPrincipal caller, CancellationToken ct) =>
        ActingCaller.PrincipalIdOf(caller) is null && Guid.TryParse(caller.FindFirst("UserId")?.Value, out var id)
            ? await session.LoadAsync<User>(id, ct)
            : null;

    /// <summary>
    /// Serialises the saves in one tenant, so the count of screens and a slug are read and written
    /// by one request at a time. Held to the end of the request's transaction.
    /// </summary>
    public static async Task LockAsync(IDocumentSession session, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, $"barakocms:screens:{session.TenantId}");
    }

    public static List<ValidationFailure> Failures(ScreenChecked check) =>
        check.Errors.Select(e => new ValidationFailure(e.Property, e.Message)).ToList();

    public static void Fill(ScreenDefinition screen, ScreenBody body, ScreenChecked check, Guid actor)
    {
        screen.Title = body.Title.Trim();
        screen.Kind = body.Kind;
        screen.ContentType = check.ContentType;
        screen.Fields = check.Fields;
        screen.Actions = check.Actions;
        screen.Tiles = check.Tiles.Count == 0 ? null : check.Tiles;
        screen.Parameters = check.Parameters.Count == 0 ? null : check.Parameters;
        screen.RoleIds = check.RoleIds;
        screen.Order = body.Order;
        screen.UpdatedAt = DateTime.UtcNow;
        screen.UpdatedBy = actor;
    }

    public static Task RecordAsync(
        IDocumentSession session, string tenantSlug, string action, ScreenDefinition screen, ClaimsPrincipal caller, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object>
        {
            ["slug"] = screen.Slug,
            ["kind"] = screen.Kind,
            ["contentType"] = screen.ContentType,
            ["roles"] = screen.RoleIds.Count,
        };

        // The count only: the slug of a saved query a tile names stays out of the audit row.
        if (screen.Kind == ScreenKinds.Dashboard)
        {
            metadata["tiles"] = screen.Tiles?.Count ?? 0;
        }

        return AuditLog.RecordAsync(session, tenantSlug, action, ActingCaller.IdOf(caller), caller.FindFirst("Username")?.Value,
            targetType: nameof(ScreenDefinition), targetId: screen.Id.ToString(), metadata: metadata, ct: ct);
    }
}
