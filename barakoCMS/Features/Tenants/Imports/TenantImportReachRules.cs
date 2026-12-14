using barakoCMS.Features.Users;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// What an import never writes: a role that reaches past its handle, and a group that grants one. The Role table is shared by
/// every tenant, and a group's roles are added to its members' roles, so a row of either that the role and group routes would
/// refuse a tenant administrator is refused here too. The job stops with one fixed sentence and the chunk commits nothing.
/// </summary>
internal static class TenantImportReachRules
{
    /// <summary>
    /// A role must be of this tenant: not flagged platform (which every tenant lists and only a platform caller edits), not a
    /// built in id or name, and with no platform capability or wildcard. Nothing is cleared and written instead, so an archive
    /// that holds one is not imported at all.
    /// </summary>
    public static void CheckRole(Role role)
    {
        if (role.IsPlatform
            || SystemRoles.Contains(role.Id)
            || SystemRoles.IsReservedName(role.Name)
            || PlatformRoles.CarriesPlatformCapability(role)
            || (role.SystemCapabilities ?? []).Any(c => string.Equals(c?.Trim(), "*", StringComparison.Ordinal)))
        {
            throw new TenantImportStopException(TenantImportMessages.ReachRow);
        }
    }

    /// <summary>Reads the roles of the ids named, as they are stored. A group is judged by what is stored, never by a guess.</summary>
    internal delegate ValueTask<IReadOnlyList<Role>> RoleLoader(IReadOnlyList<Guid> ids, CancellationToken ct);

    /// <summary>The loader of a chunk's session, or null where there is none.</summary>
    public static RoleLoader? LoaderOf(IDocumentSession? session) =>
        session is null ? null : async (ids, ct) => await session.LoadManyAsync<Role>(ct, ids);

    /// <summary>
    /// A group may not name SuperAdmin, whether or not that role's row can be read, nor any role that carries a platform
    /// capability, as the group route's guard refuses.
    /// </summary>
    public static async ValueTask CheckGroupAsync(UserGroup group, RoleLoader? load, CancellationToken ct)
    {
        var ids = (group.RoleIds ?? []).Distinct().ToList();
        if (ids.Contains(SystemRoles.SuperAdminRoleId))
        {
            throw new TenantImportStopException(TenantImportMessages.ReachRow);
        }

        if (ids.Count == 0)
        {
            return;
        }

        // Without a loader the roles cannot be read, and a group that names any is not judged by guessing.
        if (load is null)
        {
            throw new TenantImportStopException(TenantImportMessages.ReachRow);
        }

        var roles = await load(ids, ct);
        if (roles.Any(PlatformRoles.CarriesPlatformCapability))
        {
            throw new TenantImportStopException(TenantImportMessages.ReachRow);
        }
    }
}
