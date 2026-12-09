using FastEndpoints;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Retention;
using Marten;
using barakoCMS.Models;

namespace barakoCMS.Features.Roles.Erase;

/// <summary>
/// DELETE /api/roles/{id}/erase: removes a deleted role for good. It only takes a role that is
/// already deleted, so a live one cannot be destroyed in one call.
/// </summary>
internal class Endpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Delete("/api/roles/{id}/erase");
        Definition.RequireCapability(SystemCapabilities.ManageRoles, "SuperAdmin");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        await DeletedObjectLock.TakeAsync(session, DeletedObjectLock.RoleKey(req.Id), ct);
        var role = await session.LoadAsync<Role>(req.Id, ct);

        var platformCaller = await RoleScope.IsPlatformCallerAsync(HttpContext, ct);
        if (role == null || role.DeletedAt is null || (!RoleScope.Reaches(role, tenant.Slug) && !platformCaller))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // Only a platform role is refused here. Erasing a tenant's role that carries a platform
        // capability removes a grant, where restoring it would hand the capability back to whoever
        // is given the role next, so restore refuses it and erase does not.
        if (role.IsPlatform && !platformCaller)
        {
            await Send.ResponseAsync(new Response { Message = RoleScope.PlatformRoleMessage }, 403, ct);
            return;
        }

        Guid.TryParse(User.FindFirst("UserId")?.Value, out var actorId);
        await RoleErasure.QueueEraseAsync(session, tenant.Slug, role, actorId, User.FindFirst("Username")?.Value, reason: null, ct);
        await session.SaveChangesAsync(ct);

        await Send.OkAsync(new Response { Message = "Role erased" }, ct);
    }
}
