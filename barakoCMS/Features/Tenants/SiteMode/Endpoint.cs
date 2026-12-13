using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Content;
using barakoCMS.Features.Tenants.Email;
using barakoCMS.Features.Tenants.Erase;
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
/// returned. A tenant with no published site entry answers 200 with a null mode and no entry. A
/// tenant with more than one answers the Private one if any, else the oldest, with
/// <c>multiplePublished</c> true and no ETag, since a write is refused until one is left.
/// The read runs under the route's policy alone: it makes no per-type read check on the entry, so a
/// caller who passes the policy is shown the stored mode whatever the site type's read rules say.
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

        // The default tenant has no registry row, and a handle no tenant can have is not worth a lookup,
        // so both are answered before the lookup that would 404 them.
        if (TenantHandle.ProblemWith(req.Handle, SiteEntries.DefaultTenantMessage) is { } problem)
        {
            ThrowError(problem, 400);
        }

        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        using var scope = services.CreateScopeForTenant(tenant.Slug);
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

        var response = new SiteModeResponse { Tenant = tenant.Slug };
        var selection = await SiteEntries.FindAsync(session, ct);
        if (selection.Entry is { } entry)
        {
            response.EntryId = entry.Id;
            response.Mode = SiteEntries.ModeOf(entry);
            response.MultiplePublished = selection.Several;
            response.Version = (await session.Events.FetchStreamStateAsync(entry.Id, ct))?.Version ?? 0;
            if (!selection.Several)
            {
                await barakoCMS.Features.Content.Get.EntryResponse.SetETagAsync(
                    entry, session, scope.ServiceProvider.GetRequiredService<IContentSourcingPolicy>(), HttpContext, ct);
            }
        }

        await Send.OkAsync(response, ct);
    }
}

/// <summary>
/// PUT /api/tenants/{handle}/site-mode: sets the <c>Mode</c> of a named tenant's site entry to
/// <c>Live</c>, <c>Holding</c> or <c>Private</c> (platform admin, or a manager of the tenant's
/// account), as a write of that entry through the checks the site settings config write makes.
/// </summary>
/// <remarks>
/// <para>
/// The entry is read and written in a session opened for the named tenant, and the rest of its data
/// is stored as it was. What runs, in order: the write rule for fields the caller may not see or set
/// (<c>ApplyWriteAsync</c>, and a 403 if it would leave a different mode than the one asked for),
/// the tenant's own <c>site</c> type save rules (422 on a refusal), the schema validation of the
/// entry (400), and the type's before-save hooks and line totals (400). So a tenant that declared
/// more required fields, another set of options, a rule or a hook holds the write to them.
/// </para>
/// <para>
/// What does not run is the per-role Update permission on the entry: the caller is a platform admin
/// or an account manager and holds no role in the tenant, so the route's policy is what authorises
/// the write in its place.
/// </para>
/// <para>
/// A tenant with more than one published site entry answers 409, because delivery reads Private from
/// any of them and so no single entry's mode is the tenant's. A mode the entry already stores answers
/// 200 with the current ETag and appends nothing, so no version, webhook or audit entry moves.
/// </para>
/// <para>
/// The precondition is the entry's ETag, as on the content write: send the one <c>GET</c> returned
/// as <c>If-Match</c>, and a stale one answers 412. With none sent the write is bound to the version
/// read before the entry, so a racing writer is still refused, and <c>Content:Concurrency:Require</c>
/// turns a missing header into 428. An event-sourced <c>site</c> type takes <c>version</c> instead.
/// </para>
/// <para>
/// A tenant whose erase is running, or has started and not finished, answers 409 and nothing is
/// written. An erased tenant answers 404. The erase lock is held from before the entry is loaded
/// until the write is saved.
/// </para>
/// </remarks>
internal sealed class SetSiteModeEndpoint(
    IServiceProvider services,
    IQuerySession registry,
    IDocumentStore store,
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

        // The default tenant has no registry row, and a handle no tenant can have is not worth a lookup,
        // so both are answered before the lookup that would 404 them.
        if (TenantHandle.ProblemWith(req.Handle, SiteEntries.DefaultTenantMessage) is { } problem)
        {
            ThrowError(problem, 400);
        }

        if (managed.Tenant is not { } tenant) { await Send.NotFoundAsync(ct); return; }

        if (ActingCaller.IdOf(User) is not { } actorId) { await Send.UnauthorizedAsync(ct); return; }

        // An erase of the tenant holds this lock while it walks the tenant's tables, so the entry is not read or
        // written under it. Taken before the entry is loaded, so the version the write is bound to is read under it.
        await using var guard = await TenantWriteGuard.TakeAsync(store, tenant.Slug, ct);
        if (guard.Refusal is { } refused)
        {
            if (refused.Message is null) { await Send.NotFoundAsync(ct); return; }
            ThrowError(refused.Message, refused.Status);
        }

        using var scope = services.CreateScopeForTenant(tenant.Slug);
        var provider = scope.ServiceProvider;
        var session = provider.GetRequiredService<IDocumentSession>();

        // The site type's lock comes before the entry is read, as an entry update takes it: a field
        // change that starts waits for this write, and the entry and its version are read after any
        // change that finished while the lock was awaited.
        await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(session, barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.SiteType, ct);

        var (entry, versionAtLoad) = await LoadTheEntryAsync(session, tenant.Slug, ct);

        if (SiteEntries.Holds(entry, req.Mode))
        {
            await AnswerUnchangedAsync(session, provider, tenant.Slug, entry, ct);
            return;
        }

        var data = await CheckedDataAsync(provider, session, entry, req.Mode, actorId, ct);
        await RecordChangeAsync(session, tenant.Slug, entry, req.Mode, actorId, ct);

        var searchText = await ContentSearchText.BuildAsync(session, entry.ContentType, data, ct);
        var committed = await ContentUpdateCommit.CommitAsync(
            session, provider.GetRequiredService<IContentWriter>(), provider.GetRequiredService<IContentSourcingPolicy>(),
            configuration, logger, entry,
            [new barakoCMS.Events.ContentUpdated(entry.Id, data, actorId, searchText, DateTime.UtcNow)],
            req.Version, HttpContext.Request.Headers.IfMatch.ToString(), ct, versionAtLoad);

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

    /// <summary>
    /// The tenant's one published site entry and the version it had before it was read. The version
    /// is read first, so a write that lands between the two makes the data newer than the version
    /// and is refused at save, never overwritten. The entry is then loaded by id, as the content
    /// write loads the entry it changes. Throws 404 with none and 409 with more than one.
    /// </summary>
    private async Task<(Models.Content Entry, Guid? VersionAtLoad)> LoadTheEntryAsync(
        IDocumentSession session, string slug, CancellationToken ct)
    {
        var selection = await SiteEntries.FindAsync(session, ct);
        if (selection.Entry is null)
        {
            ThrowError($"Tenant '{slug}' has no published site entry to set a mode on.", 404);
        }

        if (selection.Several)
        {
            ThrowError(
                $"Tenant '{slug}' has more than one published site entry, and delivery reads Private from any of them, "
                + "so a mode set on one is not the tenant's mode. Leave one published and try again.", 409);
        }

        var versionAtLoad = await ContentUpdateCommit.VersionOfAsync(session, selection.Entry!, ct);
        var entry = await session.LoadAsync<Models.Content>(selection.Entry!.Id, ct);
        if (entry is null)
        {
            ThrowError($"Tenant '{slug}' has no published site entry to set a mode on.", 404);
        }

        return (entry!, versionAtLoad);
    }

    /// <summary>
    /// The entry's data with the mode set, after the checks the config write makes: what the caller
    /// may not set, the type's save rules, the schema, and the before-save hooks. Throws the refusal.
    /// </summary>
    private async Task<Dictionary<string, object>> CheckedDataAsync(
        IServiceProvider provider, IDocumentSession session, Models.Content entry, string mode, Guid actorId, CancellationToken ct)
    {
        var data = SiteEntries.WithMode(entry, mode);

        await provider.GetRequiredService<barakoCMS.Core.Interfaces.ISensitivityService>()
            .ApplyWriteAsync(entry, data, HttpContext, ct);
        if (!SiteEntries.HoldsAfterWrite(data, mode))
        {
            ThrowError("This caller may not set Mode on the site entry.", 403);
        }

        var rules = await ContentSaveChecks.RunRulesAsync(
            provider.GetRequiredService<IRuleEngine>(), entry, data, actorId, session, ct);
        if (rules.Refusal is { } refusal)
        {
            AddError(new FluentValidation.Results.ValidationFailure("rules", refusal));
            ThrowIfAnyErrors(422);
        }

        var valid = await provider.GetRequiredService<IContentValidatorService>()
            .ValidateAsync(entry.ContentType, data, existing: entry, caller: User);
        foreach (var error in valid.IsValid ? [] : valid.Errors)
        {
            AddError(error);
        }

        ThrowIfAnyErrors();

        foreach (var error in await ContentSaveChecks.BeforeSaveErrorsAsync(
                     provider.GetRequiredService<IContentLifecycleRunner>(), session, entry, data, actorId, ct))
        {
            AddError(error);
        }

        ThrowIfAnyErrors();
        return data;
    }

    /// <summary>The mode is already what was asked for: answers with the entry as it stands and writes nothing.</summary>
    private async Task AnswerUnchangedAsync(
        IDocumentSession session, IServiceProvider provider, string slug, Models.Content entry, CancellationToken ct)
    {
        await barakoCMS.Features.Content.Get.EntryResponse.SetETagAsync(
            entry, session, provider.GetRequiredService<IContentSourcingPolicy>(), HttpContext, ct);
        await Send.OkAsync(new SiteModeResponse
        {
            Tenant = slug,
            Mode = SiteEntries.ModeOf(entry),
            EntryId = entry.Id,
            Version = (await session.Events.FetchStreamStateAsync(entry.Id, ct))?.Version ?? 0,
        }, ct);
    }

    /// <summary>Stages the audit entry in the same save as the write, so the two commit or fail together.</summary>
    private async Task RecordChangeAsync(
        IDocumentSession session, string slug, Models.Content entry, string mode, Guid actorId, CancellationToken ct)
    {
        await AuditLog.RecordAsync(session, slug, "tenant.site_mode_changed", actorId,
            User.FindFirst("Username")?.Value, targetType: "Content", targetId: entry.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["from"] = SiteEntries.ModeOf(entry) ?? string.Empty,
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
