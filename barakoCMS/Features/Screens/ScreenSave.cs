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
        screen.RoleIds = check.RoleIds;
        screen.Order = body.Order;
        screen.UpdatedAt = DateTime.UtcNow;
        screen.UpdatedBy = actor;
    }

    public static Task RecordAsync(
        IDocumentSession session, string tenantSlug, string action, ScreenDefinition screen, ClaimsPrincipal caller, CancellationToken ct) =>
        AuditLog.RecordAsync(session, tenantSlug, action, ActingCaller.IdOf(caller), caller.FindFirst("Username")?.Value,
            targetType: nameof(ScreenDefinition), targetId: screen.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["slug"] = screen.Slug,
                ["kind"] = screen.Kind,
                ["contentType"] = screen.ContentType,
                ["roles"] = screen.RoleIds.Count,
            }, ct: ct);
}
