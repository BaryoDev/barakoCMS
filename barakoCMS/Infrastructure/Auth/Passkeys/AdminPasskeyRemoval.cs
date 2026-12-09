using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Auth.Passkeys;

/// <summary>
/// What removing someone else's passkeys does, in one place for the one and all routes: each passkey is
/// deleted and audited naming the acting administrator, and once the change is saved the owner is mailed.
/// Sessions are left as they are, as when a user removes their own passkey.
/// </summary>
internal static class AdminPasskeyRemoval
{
    public const string AuditAction = "auth.passkey.removed_by_admin";

    public static async Task RemoveAsync(
        IDocumentSession session, IEmailService email, IConfiguration config, ILogger logger,
        string tenantSlug, Guid actorId, string? actorName, User user, IReadOnlyList<PasskeyCredential> rows,
        string reason, string? ipAddress, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            session.Delete(row);
            await AuditLog.RecordAsync(session, tenantSlug, AuditAction, actorId, actorName,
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

        await session.SaveChangesAsync(ct);

        foreach (var row in rows)
        {
            await PasskeyNotice.SendRemovedByAdministratorAsync(email, config, logger, user, row.Name, ct);
        }
    }
}
