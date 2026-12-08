using barakoCMS.Features.Settings.TenantEmail;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.Email;

/// <summary>
/// GET /api/tenants/{handle}/email: a named tenant's mail override, as <c>GET /api/tenant-settings/email</c>
/// answers for the caller's own tenant (platform admin, or a manager of the tenant's account).
/// </summary>
/// <remarks>
/// The API key is never returned, only whether one is set. The default tenant has no override and
/// answers 400 with where its settings live. A tenant that does not exist, or one of an account
/// the caller does not manage, answers 404.
/// </remarks>
internal sealed class GetTenantEmailEndpoint(IQuerySession session)
    : Endpoint<TenantEmailHandleRequest, TenantEmailSettingsResponse>
{
    public override void Configure()
    {
        Get("/api/tenants/{handle}/email");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Definition.Metadata(new AccountScopedManagement());
    }

    public override async Task HandleAsync(TenantEmailHandleRequest req, CancellationToken ct)
    {
        var managed = await ManagedTenants.FindAsync(HttpContext, session, req.Handle, ct);
        if (managed.Reach is null) { await Send.ForbiddenAsync(ct); return; }

        // The default tenant has no registry row, so it is answered before the lookup that would 404 it.
        if (TenantHandle.IsDefault(req.Handle))
        {
            ThrowError(TenantEmailSettingsMap.DefaultTenantMessage, 400);
        }
        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        await Send.OkAsync(await TenantEmailSettingsMap.ReadAsync(session, tenant.Slug, ct), ct);
    }
}

/// <summary>
/// PUT /api/tenants/{handle}/email: sets a named tenant's mail override, with the body and rules of
/// <c>PUT /api/tenant-settings/email</c> (platform admin, or a manager of the tenant's account).
/// </summary>
/// <remarks>
/// The change is recorded in the named tenant's audit log, under the signed-in caller. The key is
/// stored encrypted and never returned.
/// </remarks>
internal sealed class SetTenantEmailEndpoint(IDocumentSession session, ISecretProtector protector)
    : Endpoint<SetTenantEmailRequest, TenantEmailSettingsResponse>
{
    public override void Configure()
    {
        Put("/api/tenants/{handle}/email");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Definition.Metadata(new AccountScopedManagement());
    }

    public override async Task HandleAsync(SetTenantEmailRequest req, CancellationToken ct)
    {
        var managed = await ManagedTenants.FindAsync(HttpContext, session, req.Handle, ct);
        if (managed.Reach is null) { await Send.ForbiddenAsync(ct); return; }

        // The default tenant has no registry row, so it is answered before the lookup that would 404 it.
        if (TenantHandle.IsDefault(req.Handle))
        {
            ThrowError(TenantEmailSettingsMap.DefaultTenantMessage, 400);
        }
        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        await Send.OkAsync(
            await TenantEmailSettingsMap.WriteAsync(session, protector, tenant.Slug, req.ApiKey, req.FromAddress, User, ct), ct);
    }
}

/// <summary>Whether a route handle names the default tenant, which is implicit and has no registry row.</summary>
internal static class TenantHandle
{
    public static bool IsDefault(string handle) =>
        string.Equals(handle.Trim(), Tenant.DefaultSlug, StringComparison.OrdinalIgnoreCase);
}
