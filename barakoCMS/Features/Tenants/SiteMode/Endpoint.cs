using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Content;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.SiteMode;

/// <summary>
/// GET /api/tenants/{handle}/site-mode: the site mode a named tenant stores, and the ETag to send
/// back as <c>If-Match</c> when setting it (platform admin, or a manager of the tenant's account).
/// </summary>
/// <remarks>
/// The caller's own session is for one tenant, and the API refuses a request whose tenant differs
/// from the token's. A platform admin who manages other tenants reads them here by handle instead:
/// the entry is read in a session opened for the named tenant, so no other tenant's entry can be
/// returned. A tenant with no published site entry answers 200 with a null mode and no entry.
/// </remarks>
internal sealed class GetSiteModeEndpoint(IServiceProvider services, IQuerySession registry)
    : Endpoint<SiteModeHandleRequest, SiteModeResponse>
{
    public override void Configure()
    {
        Get("/api/tenants/{handle}/site-mode");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Definition.Metadata(new AccountScopedManagement());
    }

    public override async Task HandleAsync(SiteModeHandleRequest req, CancellationToken ct)
    {
        var managed = await ManagedTenants.FindAsync(HttpContext, registry, req.Handle, ct);
        if (managed.Reach is null) { await Send.ForbiddenAsync(ct); return; }
        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        using var scope = services.CreateScopeForTenant(tenant.Slug);
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var response = new SiteModeResponse { Tenant = tenant.Slug };
        if (await SiteEntries.FindAsync(session, ct) is { } entry)
        {
            response.EntryId = entry.Id;
            response.Mode = SiteEntries.ModeOf(entry);
            response.Version = (await session.Events.FetchStreamStateAsync(entry.Id, ct))?.Version ?? 0;
            await barakoCMS.Features.Content.Get.EntryResponse.SetETagAsync(
                entry, session, scope.ServiceProvider.GetRequiredService<IContentSourcingPolicy>(), HttpContext, ct);
        }

        await Send.OkAsync(response, ct);
    }
}

/// <summary>
/// PUT /api/tenants/{handle}/site-mode: sets the <c>Mode</c> of a named tenant's site entry to
/// <c>Live</c>, <c>Holding</c> or <c>Private</c> (platform admin, or a manager of the tenant's
/// account), as a write of that entry under the same checks <c>PUT /api/contents/{id}</c> makes.
/// </summary>
/// <remarks>
/// <para>
/// The entry is read and written in a session opened for the named tenant, and the rest of its data
/// is stored as it was. The value is checked as the request (one of the three) and then as the
/// entry, against the tenant's own <c>site</c> type, so a tenant that declared more required fields
/// or another set of options holds the write to them.
/// </para>
/// <para>
/// The precondition is the entry's ETag, as on the content write: send the one <c>GET</c> returned
/// as <c>If-Match</c>, and a stale one answers 412. With none sent the write is bound to the
/// version it just read, so a racing writer is still refused, and <c>Content:Concurrency:Require</c>
/// turns a missing header into 428. An event-sourced <c>site</c> type takes <c>version</c> instead.
/// The type's save rules and lifecycle hooks are not run: the write sets one choice field of a
/// settings entry on behalf of a tenant manager, and the route's own policy is what authorises it.
/// </para>
/// </remarks>
internal sealed class SetSiteModeEndpoint(
    IServiceProvider services,
    IQuerySession registry,
    IConfiguration configuration,
    ILogger<SetSiteModeEndpoint> logger) : Endpoint<SetSiteModeRequest, SiteModeResponse>
{
    public override void Configure()
    {
        Put("/api/tenants/{handle}/site-mode");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Definition.Metadata(new AccountScopedManagement());
    }

    public override async Task HandleAsync(SetSiteModeRequest req, CancellationToken ct)
    {
        var managed = await ManagedTenants.FindAsync(HttpContext, registry, req.Handle, ct);
        if (managed.Reach is null) { await Send.ForbiddenAsync(ct); return; }
        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        if (ActingCaller.IdOf(User) is not { } actorId) { await Send.UnauthorizedAsync(ct); return; }

        using var scope = services.CreateScopeForTenant(tenant.Slug);
        var provider = scope.ServiceProvider;
        var session = provider.GetRequiredService<IDocumentSession>();

        // Loaded by id after it is found, as the content write loads the entry it changes, so the
        // version the precondition binds to is the one the session tracks for it.
        var found = await SiteEntries.FindAsync(session, ct);
        if (found is null || await session.LoadAsync<Models.Content>(found.Id, ct) is not { } entry)
        {
            ThrowError($"Tenant '{tenant.Slug}' has no published site entry to set a mode on.", 404);
            return;
        }

        var data = SiteEntries.WithMode(entry, req.Mode);
        var checkedData = await provider.GetRequiredService<IContentValidatorService>()
            .ValidateAsync(entry.ContentType, data, existing: entry, caller: User);
        if (!checkedData.IsValid)
        {
            foreach (var error in checkedData.Errors)
            {
                AddError(error);
            }

            ThrowIfAnyErrors();
        }

        await RecordChangeAsync(session, tenant.Slug, entry, req.Mode, actorId, ct);

        var searchText = await ContentSearchText.BuildAsync(session, entry.ContentType, data, ct);
        var committed = await ContentUpdateCommit.CommitAsync(
            session, provider.GetRequiredService<IContentWriter>(), provider.GetRequiredService<IContentSourcingPolicy>(),
            configuration, logger, entry,
            [new barakoCMS.Events.ContentUpdated(entry.Id, data, actorId, searchText, DateTime.UtcNow)],
            req.Version, HttpContext.Request.Headers.IfMatch.ToString(), ct);

        ThrowIfRefused(committed);

        if (committed.ETag is not null)
        {
            HttpContext.Response.Headers.ETag = committed.ETag;
        }

        await Send.OkAsync(new SiteModeResponse
        {
            Tenant = tenant.Slug,
            Mode = req.Mode,
            EntryId = entry.Id,
            Version = committed.Version,
        }, ct);
    }

    /// <summary>Stages the audit entry in the same save as the write, so the two commit or fail together.</summary>
    private async Task RecordChangeAsync(
        IDocumentSession session, string slug, Models.Content entry, string mode, Guid actorId, CancellationToken ct)
    {
        var previous = SiteEntries.ModeOf(entry);
        if (string.Equals(previous, mode, StringComparison.Ordinal))
        {
            return;
        }

        await AuditLog.RecordAsync(session, slug, "tenant.site_mode_changed", actorId,
            User.FindFirst("Username")?.Value, targetType: "Content", targetId: entry.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["from"] = previous ?? string.Empty,
                ["to"] = mode,
            }, ct: ct);
    }

    private void ThrowIfRefused(ContentCommitResult committed)
    {
        if (committed.Refusal is not { } refusal)
        {
            return;
        }

        if (refusal.OnVersion)
        {
            ThrowError(e => e.Version, refusal.Message, refusal.Status);
        }

        ThrowError(refusal.Message, refusal.Status);
    }
}
