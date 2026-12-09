using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// What removing someone else's passkeys does, in one place for the one and all routes. Each passkey
/// is deleted and audited naming the acting administrator, in the log of the tenant the passkey was
/// registered in. A call that removes nothing is audited once, in the request's tenant. When anything
/// was removed the user's sessions end everywhere, as an administrator's MFA reset ends them, and the
/// owner gets one email listing the passkeys, never the reason.
/// </summary>
internal static class AdminPasskeyRemoval
{
    public const string AuditAction = "auth.passkey.removed_by_admin";

    public const string RevokedReason = "Passkey removed by administrator";

    public static async Task RemoveAsync(
        IDocumentSession session, IEmailService email, IConfiguration config, ILogger logger, ISessionEpochService sessionEpoch,
        string requestTenantSlug, Guid actorId, string? actorName, User user, IReadOnlyList<PasskeyCredential> rows,
        string reason, string? ipAddress, CancellationToken ct)
    {
        if (rows.Count == 0)
        {
            await AuditLog.RecordAsync(session, requestTenantSlug, AuditAction, actorId, actorName,
                targetType: "User", targetId: user.Id.ToString(),
                metadata: new() { ["reason"] = reason.Trim(), ["removed"] = 0 },
                ipAddress: ipAddress, ct: ct);
            await session.SaveChangesAsync(ct);
            return;
        }

        foreach (var row in rows)
        {
            session.Delete(row);
            await AuditLog.RecordAsync(session, TenantSlugs.Normalise(row.TenantSlug), AuditAction, actorId, actorName,
                targetType: "User", targetId: user.Id.ToString(),
                metadata: new()
                {
                    ["reason"] = reason.Trim(),
                    ["passkeyId"] = row.Id.ToString(),
                    ["name"] = row.Name,
                    ["tenant"] = row.TenantSlug,
                },
                ipAddress: ipAddress, ct: ct);
        }

        await RevokeRefreshTokens.ForUserAsync(session, user.Id, RevokedReason, ct, sessionEpoch);
        await session.SaveChangesAsync(ct);

        await PasskeyNotice.SendRemovedByAdministratorAsync(email, config, logger, user, rows.Select(r => r.Name).ToList(), ct);
    }
}
