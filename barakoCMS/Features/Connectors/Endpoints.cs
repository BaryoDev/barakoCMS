using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Marten.Patching;
using System.Text.RegularExpressions;

namespace barakoCMS.Features.Connectors;

/// <summary>
/// Shared plumbing for the connector slices: the role names that gated them before capabilities,
/// and how a change is recorded.
/// </summary>
/// <remarks>
/// SuperAdmin and Admin gated every route here, read and write alike, which is why one legacy list
/// serves both <see cref="SystemCapabilities.ViewConnectors"/> and
/// <see cref="SystemCapabilities.ManageConnectors"/>: the fallback preserves what the names already
/// opened, and the split is about what a role created at runtime can be given.
///
/// Configuring a connector is credential management rather than content editing, and "who added a
/// credential pointing where" is the first question a security review asks, which is why every one
/// of these writes an audit entry naming the connector and never its secrets.
/// </remarks>
internal static class ConnectorGate
{
    internal static readonly IReadOnlyList<string> LegacyRoles = CapabilityGate.AdminLegacyRoles;

    internal static readonly RequiredCapability ManageGate = new(SystemCapabilities.ManageConnectors, [.. LegacyRoles]);

    /// <summary>Whether the signed-in caller may manage connectors, and so see what they may send.</summary>
    internal static Task<bool> MayManageAsync(HttpContext http, CancellationToken ct) =>
        CapabilityGateProcessor.HoldsAsync(http, ManageGate, ct);

    /// <summary>
    /// The audit entries for a change of the grant: the lists before and after, as field names. Left
    /// out when neither list holds anything, so a connector without grants audits as it always did.
    /// </summary>
    internal static Dictionary<string, object> WithGrants(
        Dictionary<string, object>? extra, IEnumerable<string>? before, IEnumerable<string>? after)
    {
        var merged = extra is null ? new Dictionary<string, object>() : new Dictionary<string, object>(extra);
        var (was, now) = (ConnectorGrants.Line(before), ConnectorGrants.Line(after));
        if (was.Length > 0 || now.Length > 0)
        {
            merged["allowedFieldsBefore"] = was;
            merged["allowedFieldsAfter"] = now;
        }

        return merged;
    }

    /// <param name="actorName">The name to record, when it is not the caller's: a file applied by the host is <c>config:&lt;file&gt;</c>.</param>
    internal static Task AuditAsync(
        IDocumentSession session,
        string tenantSlug,
        string action,
        Connector connector,
        System.Security.Claims.ClaimsPrincipal user,
        Dictionary<string, object>? extra = null,
        CancellationToken ct = default,
        string? actorName = null)
    {
        var actorId = Guid.TryParse(user.FindFirst("UserId")?.Value, out var parsed) ? parsed : (Guid?)null;

        var metadata = new Dictionary<string, object>
        {
            ["slug"] = connector.Slug,
            ["baseUrl"] = connector.BaseUrl,
            ["auth"] = connector.Auth.ToString(),
            // The names of the secrets held, never a value. An audit trail that quotes a credential
            // puts it in the one table designed never to be deleted from.
            ["secretKeys"] = string.Join(", ", connector.SecretKeys),
        };

        if (extra is not null)
        {
            foreach (var pair in extra) metadata[pair.Key] = pair.Value;
        }

        return AuditLog.RecordAsync(session, tenantSlug, action, actorId, actorName ?? user.FindFirst("Username")?.Value,
            targetType: nameof(Connector), targetId: connector.Id.ToString(), metadata: metadata, ct: ct);
    }
}

/// <summary>A connector list request. <c>deleted=true</c> lists the deleted connectors instead of the live ones.</summary>
internal sealed class ListConnectorsRequest : ListRequest
{
    public bool? Deleted { get; set; }
}

internal sealed class ListConnectorsEndpoint(
    IQuerySession session) : Endpoint<ListConnectorsRequest, PaginatedResponse<ConnectorResponse>>
{
    public override void Configure()
    {
        Get("/api/connectors");
        Definition.RequireCapability(SystemCapabilities.ViewConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(ListConnectorsRequest req, CancellationToken ct)
    {
        var showGrants = await ConnectorGate.MayManageAsync(HttpContext, ct);

        // The deleted list names the secrets a connector kept and is the way to a restore, so it
        // needs what the delete needs, where the live list needs only the view capability.
        if (req.Deleted == true && !showGrants)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var all = session.Query<Connector>();
        var wanted = req.Deleted == true ? all.Where(c => c.DeletedAt != null) : all.Live();
        var page = await wanted.OrderBy(c => c.Name).ToPagedResponseAsync(req, ct);

        await Send.ResponseAsync(page.Map(c => ConnectorResponse.From(c, showGrants)), cancellation: ct);
    }
}

internal sealed class GetConnectorEndpoint(IQuerySession session) : EndpointWithoutRequest<ConnectorResponse>
{
    public override void Configure()
    {
        Get("/api/connectors/{slug}");
        Definition.RequireCapability(SystemCapabilities.ViewConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var connector = await session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == slug, ct);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(ConnectorResponse.From(connector, await ConnectorGate.MayManageAsync(HttpContext, ct)), cancellation: ct);
    }
}

internal sealed class CreateConnectorEndpoint(
    IDocumentSession session,
    IConnectorSecretProtector protector,
    ISensitivityService sensitivity,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<SaveConnectorRequest, ConnectorResponse>
{
    public override void Configure()
    {
        Post("/api/connectors");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(SaveConnectorRequest req, CancellationToken ct)
    {
        var problem = ConnectorRules.Check(req);
        if (problem is not null)
        {
            ThrowError(problem, 400);
            return;
        }

        if (ConnectorRules.CarriesSecret(req) && !protector.IsConfigured)
        {
            // Fail closed and name the setting. Storing the credential in the clear because no key
            // was configured is the one outcome nobody would choose and nobody would notice.
            ThrowError("Connectors:Key is not configured, so a credential cannot be stored. Set it and restart.", 400);
            return;
        }

        await ConnectorLock.TakeAsync(session, req.Slug.Trim(), ct, req.AllowedFields);

        if (await session.Query<Connector>().Live().AnyAsync(c => c.Slug == req.Slug, ct))
        {
            ThrowError($"A connector with the slug '{req.Slug}' already exists.", 409);
            return;
        }

        var grants = await ConnectorGrantRules.NextAsync(
            session, sensitivity, ConfigCaller.ForUser(User), req.AllowedFields, stored: null, moved: false, ct, writer: session);
        if (grants.Refusal is not null)
        {
            ThrowError(grants.Refusal, grants.Forbidden ? 403 : grants.Busy ? 409 : 400);
            return;
        }

        var slug = req.Slug.Trim().ToLowerInvariant();

        // A deleted connector still holds its slug. Creating one with that slug erases the deleted
        // one first, in the same save, which is what a role does with its name.
        await ConnectorErasure.ReleaseDeletedSlugAsync(session, tenant.Slug, slug, User, null, ct);

        var connector = new Connector
        {
            Id = Guid.NewGuid(),
            Name = req.Name.Trim(),
            Slug = slug,
            BaseUrl = req.BaseUrl.Trim(),
            Auth = Enum.Parse<ConnectorAuth>(req.Auth, ignoreCase: true),
            Settings = req.Settings,
            Enabled = req.Enabled,
            ProbePath = string.IsNullOrWhiteSpace(req.ProbePath) ? "/" : req.ProbePath.Trim(),
            AllowedFields = grants.Entries,
        };

        connector.SecretKeys = StoreSecrets(connector.Id, req.Secrets);
        await ConnectorInboundWriter.ApplyAsync(session, protector, connector, req.Inbound, [], ct);
        session.Store(connector);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.created", connector, User,
            extra: ConnectorGate.WithGrants(null, null, connector.AllowedFields), ct: ct);
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(ConnectorResponse.From(connector, showGrants: true), cancellation: ct);
    }

    private List<string> StoreSecrets(Guid connectorId, Dictionary<string, string>? secrets)
    {
        var names = new List<string>();
        if (secrets is null) return names;

        foreach (var (key, value) in secrets)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;

            session.Store(new ConnectorSecret
            {
                Id = Guid.NewGuid(),
                ConnectorId = connectorId,
                Key = key,
                ProtectedValue = protector.Protect(value),
            });
            names.Add(key);
        }

        return names;
    }
}

internal sealed class UpdateConnectorEndpoint(
    IDocumentSession session,
    IConnectorSecretProtector protector,
    ISensitivityService sensitivity,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<SaveConnectorRequest, ConnectorResponse>
{
    public override void Configure()
    {
        Put("/api/connectors/{slug}");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(SaveConnectorRequest req, CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var connector = await ConnectorLock.LoadLiveAsync(session, slug, ct, req.AllowedFields);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // The slug is what a request definition references, so it is not editable here. Renaming it
        // would break every reference silently, and the delete path already refuses for that reason.
        req.Slug = connector.Slug;
        ConnectorInboundWriter.KeepStored(req.Inbound, connector.Inbound);

        var problem = ConnectorRules.Check(req);
        if (problem is not null)
        {
            ThrowError(problem, 400);
            return;
        }

        if (ConnectorRules.CarriesSecret(req) && !protector.IsConfigured)
        {
            ThrowError("Connectors:Key is not configured, so a credential cannot be stored. Set it and restart.", 400);
            return;
        }

        await RequireSecretsReenteredAsync(connector, req, ct);

        await RequireClientSecretReenteredAsync(connector, req, ct);

        // Before anything is changed, so a refused grant leaves the connector as it was. A move of
        // the base URL clears the stored grant and judges the list sent with it as all new.
        var grantsBefore = connector.AllowedFields is null ? null : new List<string>(connector.AllowedFields);
        var grants = await ConnectorGrantRules.NextAsync(
            session, sensitivity, ConfigCaller.ForUser(User), req.AllowedFields, connector.AllowedFields,
            ConnectorOrigin.Moved(connector.BaseUrl, req.BaseUrl), ct, writer: session);
        if (grants.Refusal is not null)
        {
            ThrowError(grants.Refusal, grants.Forbidden ? 403 : grants.Busy ? 409 : 400);
            return;
        }

        connector.Name = req.Name.Trim();
        connector.BaseUrl = req.BaseUrl.Trim();
        connector.Auth = Enum.Parse<ConnectorAuth>(req.Auth, ignoreCase: true);
        connector.Settings = req.Settings;
        connector.Enabled = req.Enabled;
        connector.ProbePath = string.IsNullOrWhiteSpace(req.ProbePath) ? "/" : req.ProbePath.Trim();
        connector.AllowedFields = grants.Entries;
        connector.UpdatedAt = DateTime.UtcNow;

        var changedSecrets = await ApplySecretsAsync(connector, req.Secrets, ct);

        await ConnectorInboundWriter.ApplyAsync(session, protector, connector, req.Inbound, changedSecrets, ct);

        session.Store(connector);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.updated", connector, User,
            extra: ConnectorGate.WithGrants(
                changedSecrets.Count > 0
                    ? new Dictionary<string, object> { ["secretsChanged"] = string.Join(", ", changedSecrets) }
                    : null,
                grantsBefore, connector.AllowedFields),
            ct: ct);

        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(ConnectorResponse.From(connector, showGrants: true), cancellation: ct);
    }

    /// <summary>
    /// The client secret goes to the token URL and nowhere else, so the same reasoning applies to
    /// it: an edit must not send a secret its editor cannot read somewhere nobody entered it for.
    /// The whole URL is compared, not the origin. A token endpoint is one exact address, and
    /// another path on a shared identity host can be another party's.
    /// </summary>
    private async Task RequireClientSecretReenteredAsync(Connector connector, SaveConnectorRequest req, CancellationToken ct)
    {
        var tokenUrl = req.Settings?.GetValueOrDefault(ConnectorSettingKeys.TokenUrl)?.Trim();

        if (!string.IsNullOrEmpty(tokenUrl)
            && !string.Equals(
                connector.Settings?.GetValueOrDefault(ConnectorSettingKeys.TokenUrl)?.Trim(), tokenUrl, StringComparison.Ordinal)
            && req.Secrets?.ContainsKey(ConnectorSecretKeys.ClientSecret) != true
            && await session.Query<ConnectorSecret>()
                .AnyAsync(s => s.ConnectorId == connector.Id && s.Key == ConnectorSecretKeys.ClientSecret, ct))
        {
            AddError(new FluentValidation.Results.ValidationFailure($"secrets.{ConnectorSecretKeys.ClientSecret}",
                "The token URL is new or has changed, so the stored "
                + $"{ConnectorSecretKeys.ClientSecret} has to be entered again, or cleared, before the connector can be saved."));

            ThrowIfAnyErrors();
        }
    }

    private async Task RequireSecretsReenteredAsync(Connector connector, SaveConnectorRequest req, CancellationToken ct)
    {
        if (ConnectorOrigin.Same(connector.BaseUrl, req.BaseUrl)) return;

        // An absent secret normally means "keep it", because the form cannot show it. That cannot
        // hold across a move to another origin: the credential was entered for the old one, and
        // whoever edits the connector may never have seen it. Each stored secret has to be
        // entered again or cleared in the same request.
        var storedKeys = await session.Query<ConnectorSecret>()
            .Where(s => s.ConnectorId == connector.Id)
            .Select(s => s.Key)
            .ToListAsync(ct);

        // The inbound secret verifies what the party sends here and is never sent to the base URL.
        foreach (var key in storedKeys.Distinct()
                     .Where(k => k != ConnectorSecretKeys.InboundSecret && (req.Secrets is null || !req.Secrets.ContainsKey(k))))
        {
            AddError(new FluentValidation.Results.ValidationFailure($"secrets.{key}",
                $"The base URL now points at a different scheme, host or port, so the stored {key} "
                + "has to be entered again, or cleared, before the connector can be saved."));
        }

        ThrowIfAnyErrors();
    }

    private async Task<List<string>> ApplySecretsAsync(
        Connector connector, Dictionary<string, string>? secrets, CancellationToken ct)
    {
        var changedSecrets = new List<string>();
        if (secrets is null) return changedSecrets;

        var existing = await session.Query<ConnectorSecret>()
            .Where(s => s.ConnectorId == connector.Id)
            .ToListAsync(ct);

        foreach (var (key, value) in secrets)
        {
            var current = existing.FirstOrDefault(s => s.Key == key);

            if (string.IsNullOrWhiteSpace(value))
            {
                // Empty removes it. Absent leaves it alone, which is the case that matters: the
                // form cannot show the current value, so it cannot send it back unchanged.
                if (current is not null)
                {
                    session.Delete(current);
                    connector.SecretKeys.Remove(key);
                    changedSecrets.Add($"{key} cleared");
                }
                continue;
            }

            if (current is null)
            {
                session.Store(new ConnectorSecret
                {
                    Id = Guid.NewGuid(),
                    ConnectorId = connector.Id,
                    Key = key,
                    ProtectedValue = protector.Protect(value),
                });
                if (!connector.SecretKeys.Contains(key)) connector.SecretKeys.Add(key);
            }
            else
            {
                current.ProtectedValue = protector.Protect(value);
                current.UpdatedAt = DateTime.UtcNow;
                session.Store(current);
            }

            changedSecrets.Add($"{key} set");
        }

        return changedSecrets;
    }
}

internal sealed class DeleteConnectorEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/connectors/{slug}");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var connector = await ConnectorLock.LoadLiveAsync(session, slug, ct);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // Marked, not removed. The secrets stay encrypted where they are through the restore window
        // and every reader skips a deleted connector, so nothing can read or use them. Erase is what
        // removes them.
        connector.DeletedAt = DateTime.UtcNow;
        session.Store(connector);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.deleted", connector, User,
            extra: ConnectorGate.WithGrants(null, connector.AllowedFields, null), ct: ct);
        await session.SaveChangesAsync(ct);

        await Send.NoContentAsync(ct);
    }
}

/// <summary>POST /api/connectors/{slug}/restore: brings a deleted connector back with the secrets it kept.</summary>
internal sealed class RestoreConnectorEndpoint(
    IDocumentSession session,
    ISensitivityService sensitivity,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<ConnectorResponse>
{
    public override void Configure()
    {
        Post("/api/connectors/{slug}/restore");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        // The grant is read before the lock to know which type locks come first, and read again
        // under it. It only changes by an erase or a restore, so a difference means the connector
        // is not what this call meant to restore.
        var seen = await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == slug && c.DeletedAt != null, ct);
        await ConnectorLock.TakeAsync(session, slug, ct, seen?.AllowedFields);

        var connector = await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == slug && c.DeletedAt != null, ct);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (!ConnectorGrants.SetOf(seen?.AllowedFields).SetEquals(ConnectorGrants.SetOf(connector.AllowedFields)))
        {
            ThrowError("The connector changed while it was being restored. Try again.", 409);
            return;
        }

        // Deleted connectors are skipped by the grant checks on a field change, so what the connector
        // was granted may have been removed, hidden or put out of this caller's reach since. Each
        // entry is judged as a new one by the caller restoring it, as an update judges one it adds.
        var grants = await ConnectorGrantRules.NextAsync(
            session, sensitivity, ConfigCaller.ForUser(User), connector.AllowedFields, stored: null, moved: false, ct, writer: session);
        if (grants.Refusal is not null)
        {
            ThrowError(grants.Refusal, grants.Forbidden ? 403 : grants.Busy ? 409 : 400);
            return;
        }

        connector.DeletedAt = null;
        connector.UpdatedAt = DateTime.UtcNow;
        session.Store(connector);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.restored", connector, User,
            extra: ConnectorGate.WithGrants(null, null, connector.AllowedFields), ct: ct);
        await session.SaveChangesAsync(ct);

        await Send.ResponseAsync(ConnectorResponse.From(connector, showGrants: true), cancellation: ct);
    }
}

/// <summary>
/// DELETE /api/connectors/{slug}/erase: removes a deleted connector and its secrets for good. It
/// only takes a connector that is already deleted, so a live one cannot be destroyed in one call.
/// </summary>
internal sealed class EraseConnectorEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/connectors/{slug}/erase");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        await ConnectorLock.TakeAsync(session, slug, ct);

        var connector = await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == slug && c.DeletedAt != null, ct);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await ConnectorErasure.QueueEraseAsync(session, connector, ct);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.erased", connector, User,
            extra: ConnectorGate.WithGrants(null, connector.AllowedFields, null), ct: ct);
        await session.SaveChangesAsync(ct);

        await Send.NoContentAsync(ct);
    }
}

internal sealed class TestConnectorEndpoint(
    IDocumentSession session,
    IConnectorSender sender,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<TestConnectorResponse>
{
    public override void Configure()
    {
        Post("/api/connectors/{slug}/test");
        Definition.RequireCapability(SystemCapabilities.ManageConnectors, ConnectorGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var slug = Route<string>("slug") ?? string.Empty;

        if (!Slugs.IsValid(slug))
        {
            ThrowError("That is not a connector slug: lowercase letters, digits and hyphens only.", 400);
            return;
        }

        var connector = await session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == slug, ct);

        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var result = await sender.ProbeAsync(connector, ct);
        var described = result.Describe();

        // The probe was out with no lock held. An erase or a delete that committed meanwhile leaves
        // nothing to patch, and a test recorded for it would be an audit row for a connector that
        // is gone.
        connector = await ConnectorLock.LoadLiveAsync(session, slug, ct);
        if (connector is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        // The two fields a test owns, patched. Storing the document read before the probe would
        // write every field back as it was then, and undo an update that landed while the probe
        // was out.
        session.Patch<Connector>(connector.Id).Set(x => x.LastTestedAt, (DateTime?)DateTime.UtcNow);
        session.Patch<Connector>(connector.Id).Set(x => x.LastTestResult, described);

        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.tested", connector, User,
            extra: new Dictionary<string, object> { ["result"] = described },
            ct: ct);

        await session.SaveChangesAsync(ct);

        // The status code and the round trip. Not the body: a 401 from an OAuth provider frequently
        // contains the credential that was sent, so echoing it would be the leak this feature spends
        // a separate document avoiding.
        await Send.ResponseAsync(new TestConnectorResponse
        {
            Succeeded = result.Succeeded,
            StatusCode = result.StatusCode,
            ElapsedMs = result.ElapsedMs,
            Error = result.Error,
        }, cancellation: ct);
    }
}

internal static partial class ConnectorRules
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}\\z")]
    private static partial Regex SlugShape();

    internal static bool CarriesSecret(SaveConnectorRequest req) =>
        req.Secrets is { Count: > 0 } || !string.IsNullOrWhiteSpace(req.Inbound?.Secret);

    /// <summary>Returns the reason a request is not acceptable, or null.</summary>
    internal static string? Check(SaveConnectorRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) return "Name is required.";
        if (string.IsNullOrWhiteSpace(req.Slug)) return "Slug is required.";

        if (!SlugShape().IsMatch(req.Slug))
        {
            return "Slug must be lowercase letters, digits and hyphens, starting with a letter or digit.";
        }

        if (!Enum.TryParse<ConnectorAuth>(req.Auth, ignoreCase: true, out _))
        {
            return $"Auth must be one of: {string.Join(", ", Enum.GetNames<ConnectorAuth>())}.";
        }

        // An early refusal, not the guard. The address that gets dialled is checked when the socket
        // opens, which is the only check a DNS answer that changes afterwards cannot get around.
        if (!Uri.TryCreate(req.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "BaseUrl must be an absolute http or https URL.";
        }

        // The probe carries the connector's credentials, so its path has to stay on the base URL's
        // host. A leading "//", a backslash, or a scheme would make it a URL of its own.
        var probe = string.IsNullOrWhiteSpace(req.ProbePath) ? "/" : req.ProbePath.Trim();
        if (!probe.StartsWith('/') || probe.StartsWith("//") || probe.Contains('\\') || probe.Any(char.IsControl))
        {
            return "ProbePath must be a path on the base URL that starts with a single '/', such as /health.";
        }

        // Settings are stored and returned as they are, so a credential does not belong in them.
        // Refused rather than moved into the secrets: the sender reads only the secret names
        // ConnectorSecretKeys lists, so a moved value would be stored where nothing reads it, and
        // the setting would disappear from the answer without the caller being told why.
        var credential = req.Settings?.Keys.FirstOrDefault(
            key => CredentialNames.IsCredential(key) && !KnownSettings.Contains(key));
        if (credential is not null)
        {
            return $"The setting '{credential}' reads as a credential, and settings are stored and returned as "
                 + $"plain text. Send it in secrets instead ({string.Join(", ", ConnectorSecretKeys.All)}), "
                 + "which are encrypted and never returned.";
        }

        if (req.Secrets?.Keys.Any(k => string.Equals(k, ConnectorSecretKeys.InboundSecret, StringComparison.OrdinalIgnoreCase)) == true)
        {
            return $"{ConnectorSecretKeys.InboundSecret} is set through the inbound section (inbound.secret), not through secrets.";
        }

        return CheckInbound(req.Inbound);
    }

    private const int MaxAllowedEvents = 100;
    private const int MaxEventNameLength = 200;

    private static string? CheckInbound(SaveConnectorInbound? inbound)
    {
        if (inbound is null) return null;

        if (!Enum.TryParse<InboundWebhookScheme>(inbound.Scheme ?? nameof(InboundWebhookScheme.Hmac), ignoreCase: true, out var scheme)
            || !Enum.IsDefined(scheme))
        {
            return $"Inbound scheme must be one of: {string.Join(", ", Enum.GetNames<InboundWebhookScheme>())}.";
        }

        var events = inbound.AllowedEvents ?? [];
        if (events.Count > MaxAllowedEvents) return $"Inbound allowedEvents holds at most {MaxAllowedEvents} names.";
        if (events.Any(e => string.IsNullOrWhiteSpace(e) || e.Length > MaxEventNameLength || e.Any(char.IsControl)))
        {
            return $"Inbound allowedEvents names are not blank, at most {MaxEventNameLength} characters and have no control characters.";
        }

        // Verification reads a Svix secret as base64, and a secret that is not would answer every
        // delivery as a bad signature with nothing to say why.
        if (scheme == InboundWebhookScheme.Svix && !string.IsNullOrWhiteSpace(inbound.Secret) && !IsSvixSecret(inbound.Secret))
        {
            return "A Svix inbound secret is the base64 key, optionally prefixed whsec_.";
        }

        return null;
    }

    private static bool IsSvixSecret(string secret)
    {
        var key = secret.StartsWith("whsec_", StringComparison.Ordinal) ? secret["whsec_".Length..] : secret;
        return key.Length > 0 && Convert.TryFromBase64String(key, new byte[key.Length], out _);
    }

    /// <summary>
    /// The settings the auth modes read. <c>TokenUrl</c> holds the word "token" and is an address,
    /// not a credential.
    /// </summary>
    private static readonly HashSet<string> KnownSettings = new(StringComparer.Ordinal)
    {
        ConnectorSettingKeys.Username, ConnectorSettingKeys.HeaderName, ConnectorSettingKeys.TokenUrl,
        ConnectorSettingKeys.ClientId, ConnectorSettingKeys.Scope, ConnectorSettingKeys.Audience,
        ConnectorSettingKeys.ClientAuth, ConnectorSettingKeys.IdempotencyHeader,
    };
}

/// <summary>
/// Writes the inbound section of a save: the scheme and events on the connector, the secret as a
/// protected <see cref="ConnectorSecret"/> like every other credential of it.
/// </summary>
internal static class ConnectorInboundWriter
{
    /// <summary>An inbound section that leaves out the scheme or the events keeps what is stored.</summary>
    public static void KeepStored(SaveConnectorInbound? inbound, ConnectorInbound? stored)
    {
        if (inbound is null || stored is null) return;

        inbound.Scheme ??= stored.Scheme;
        inbound.AllowedEvents ??= stored.AllowedEvents.ToList();
    }

    public static async Task ApplyAsync(
        IDocumentSession session, IConnectorSecretProtector protector, Connector connector,
        SaveConnectorInbound? inbound, List<string> changed, CancellationToken ct)
    {
        if (inbound is null) return;

        connector.Inbound = new ConnectorInbound
        {
            Scheme = Enum.Parse<InboundWebhookScheme>(inbound.Scheme ?? nameof(InboundWebhookScheme.Hmac), ignoreCase: true).ToString(),
            AllowedEvents = (inbound.AllowedEvents ?? []).Select(e => e.Trim()).Distinct(StringComparer.Ordinal).ToList(),
        };

        if (inbound.Secret is null) return;

        var existing = await session.Query<ConnectorSecret>()
            .FirstOrDefaultAsync(s => s.ConnectorId == connector.Id && s.Key == ConnectorSecretKeys.InboundSecret, ct);

        if (string.IsNullOrWhiteSpace(inbound.Secret))
        {
            if (existing is null) return;

            session.Delete(existing);
            connector.SecretKeys.Remove(ConnectorSecretKeys.InboundSecret);
            changed.Add($"{ConnectorSecretKeys.InboundSecret} cleared");
            return;
        }

        if (existing is null)
        {
            session.Store(new ConnectorSecret
            {
                Id = Guid.NewGuid(),
                ConnectorId = connector.Id,
                Key = ConnectorSecretKeys.InboundSecret,
                ProtectedValue = protector.Protect(inbound.Secret.Trim()),
            });
            if (!connector.SecretKeys.Contains(ConnectorSecretKeys.InboundSecret))
                connector.SecretKeys.Add(ConnectorSecretKeys.InboundSecret);
        }
        else
        {
            existing.ProtectedValue = protector.Protect(inbound.Secret.Trim());
            existing.UpdatedAt = DateTime.UtcNow;
            session.Store(existing);
        }

        changed.Add($"{ConnectorSecretKeys.InboundSecret} set");
    }
}
