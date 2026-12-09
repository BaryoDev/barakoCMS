using System.Security.Claims;
using barakoCMS.Features.Users;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// The checks the admin passkey routes share with <c>POST /api/users/{userId}/mfa/reset</c>: the
/// capability has to come from one of the caller's global roles, an administrator does not act on
/// their own account here, the target has to belong to the caller's tenant, and only a SuperAdmin
/// acts on a user who holds a platform role.
/// </summary>
internal static class AdminPasskeyGuard
{
    internal const string SelfMessage = "Use your own passkey settings to remove your passkeys.";

    internal const string GlobalRoleMessage =
        "Managing another user's passkeys needs manage_users in a global role, not only through a tenant membership.";

    internal const string PlatformTargetMessage =
        "This user holds a platform role, so only a platform administrator (SuperAdmin) can manage their passkeys.";

    internal readonly record struct Verdict(User? Target, Guid ActorId, int Status, string? Message)
    {
        public bool Allowed => Target is not null;

        /// <summary>Answers a 404 or 403. A 400 is thrown by the endpoint as a validation error, as the MFA reset does.</summary>
        public Task SendAsync(HttpContext http, CancellationToken ct) =>
            Status == 404
                ? http.Response.SendNotFoundAsync(ct)
                : http.Response.SendAsync(new RefusalBody(Message ?? string.Empty), Status, cancellation: ct);
    }

    internal sealed record RefusalBody(string Message);

    public static async Task<Verdict> CheckAsync(
        IQuerySession session, TenantContext tenant, IConfiguration configuration, ClaimsPrincipal caller,
        Guid userId, bool refuseSelf, CancellationToken ct)
    {
        if (!await PlatformRoles.MayManageUsersAsync(session, caller, configuration, ["SuperAdmin"], ct))
        {
            return new(null, Guid.Empty, 403, GlobalRoleMessage);
        }

        Guid.TryParse(caller.FindFirst("UserId")?.Value, out var actorId);
        if (refuseSelf && actorId == userId)
        {
            return new(null, actorId, 400, SelfMessage);
        }

        var user = await session.LoadAsync<User>(userId, ct);
        if (user is null || !await PlatformRoles.InTenantAsync(session, tenant, user, ct))
        {
            return new(null, actorId, 404, null);
        }

        if (await PlatformRoles.HoldsPlatformRoleAsync(session, configuration, user, ct)
            && !await PlatformRoles.IsSuperAdminAsync(session, caller, ct))
        {
            return new(null, actorId, 403, PlatformTargetMessage);
        }

        return new(user, actorId, 200, null);
    }
}
