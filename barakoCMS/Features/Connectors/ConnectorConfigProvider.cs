using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Connectors;

/// <summary>
/// A connector as its document. <see cref="Secrets"/> names the credentials it holds, and never
/// carries a value.
/// </summary>
internal sealed record ConnectorConfig(
    string? Name,
    string? BaseUrl,
    string? Auth,
    Dictionary<string, string>? Settings,
    bool Enabled,
    string? ProbePath,
    List<string>? Secrets,
    ConnectorInboundConfig? Inbound = null,
    List<string>? AllowedFields = null)
{
    public static ConnectorConfig Of(Connector connector) => new(
        connector.Name, connector.BaseUrl, connector.Auth.ToString(),
        new Dictionary<string, string>(connector.Settings ?? [], StringComparer.Ordinal), connector.Enabled,
        string.IsNullOrWhiteSpace(connector.ProbePath) ? "/" : connector.ProbePath,
        connector.SecretKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
        connector.Inbound is null ? null : ConnectorInboundConfig.Normalised(connector.Inbound.Scheme, connector.Inbound.AllowedEvents));

    /// <summary>Everything compared between what is stored and what is declared: all but the secrets.</summary>
    public ConnectorConfig WithoutSecrets() => this with
    {
        Name = Name?.Trim(),
        BaseUrl = BaseUrl?.Trim(),
        Auth = Enum.TryParse<ConnectorAuth>(Auth, ignoreCase: true, out var auth) ? auth.ToString() : Auth,
        Settings = new Dictionary<string, string>(Settings ?? [], StringComparer.Ordinal),
        ProbePath = string.IsNullOrWhiteSpace(ProbePath) ? "/" : ProbePath.Trim(),
        Secrets = null,
        AllowedFields = null,
        Inbound = Inbound is null ? null : ConnectorInboundConfig.Normalised(Inbound.Scheme, Inbound.AllowedEvents),
    };
}

/// <summary>The inbound section as its document. The inbound secret is a held secret, listed by name in <c>secrets</c>.</summary>
internal sealed record ConnectorInboundConfig(string? Scheme, List<string>? AllowedEvents)
{
    public static ConnectorInboundConfig Normalised(string? scheme, IEnumerable<string>? events) => new(
        Enum.TryParse<InboundWebhookScheme>(scheme, ignoreCase: true, out var parsed) ? parsed.ToString() : scheme,
        (events ?? []).Select(e => e?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList());
}

/// <summary>
/// The <c>connectors</c> section: each connector of the tenant under its slug, its secrets by name.
/// </summary>
/// <remarks>
/// <para>
/// A secret is carried by reference only. The export lists the names a connector holds and no
/// value, and a document whose <c>secrets</c> is anything but a list of names is refused, so an
/// apply cannot store a credential it was handed in a file. A name the document lists that the
/// tenant does not hold is a note: set it with <c>PUT /api/connectors/{slug}</c>.
/// </para>
/// <para>
/// <c>allowedFields</c> lists the Sensitive or Members fields the connector may send, as
/// <c>Type.Field</c>. Only a caller who may manage connectors is given it by an export. Absent in a
/// document keeps the stored list, an empty list clears it, and a base URL that moves clears it,
/// so a promotion of an export taken without it never drops a grant.
/// </para>
/// <para>
/// A held secret the document does not list is cleared, destructively. So is every held secret when
/// the base URL moves to another origin, and the client secret when the token URL changes: the rule
/// <c>PUT /api/connectors/{slug}</c> applies, since a credential entered for one address must not be
/// sent to another by somebody who never saw it. A connector the document leaves out is deleted,
/// destructively, and keeps its secrets until it is erased. A deleted connector is not exported or
/// planned against, and a document that names its slug replaces it.
/// </para>
/// </remarks>
internal sealed class ConnectorConfigProvider(
    IDocumentSession session,
    TenantContext tenant,
    ISensitivityService sensitivity,
    ICallerCapabilities capabilities,
    IConfiguration configuration) : IConfigProvider
{
    public string Section => "connectors";

    public int Order => 500;

    public string ReadCapability => SystemCapabilities.ViewConnectors;

    public string WriteCapability => SystemCapabilities.ManageConnectors;

    public async Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken ct)
    {
        var connectors = await session.Query<Connector>().Live().ToListAsync(ct);
        var showGrants = await MayManageGrantsAsync(caller, ct);

        return new ConfigSectionExport
        {
            Documents = connectors.ToDictionary(
                c => c.Slug,
                c => ConfigJson.ToElement(ConnectorConfig.Of(c) with
                {
                    AllowedFields = showGrants && c.AllowedFields is { Count: > 0 } ? [.. c.AllowedFields] : null,
                }),
                StringComparer.Ordinal),
        };
    }

    /// <summary>Whether grants are shown to this caller: the host applying a file, or a manager of connectors.</summary>
    private async Task<bool> MayManageGrantsAsync(ConfigCaller caller, CancellationToken ct) =>
        caller.Principal is not { } principal || await capabilities.HoldsAsync(principal, WriteCapability, ct);

    public async Task<ConfigSectionPlan> PlanAsync(
        IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken ct)
    {
        var errors = new List<string>();
        var notes = new List<string>();
        var changes = new List<ConfigChange>();
        var stored = (await session.Query<Connector>().Live().ToListAsync(ct)).ToDictionary(c => c.Slug, StringComparer.Ordinal);
        var deleted = (await session.Query<Connector>().Where(c => c.DeletedAt != null).Select(c => c.Slug).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);

        // The export's rule: a plan shows a grant only to a caller who may manage connectors. For any
        // other caller it never reads or compares the stored list, so what it says cannot tell a
        // stored entry from one that is not, or a changed grant from an unchanged one.
        var showGrants = await MayManageGrantsAsync(caller, ct);

        foreach (var (slug, document) in desired.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (Read(slug, document, errors) is not { } config)
            {
                continue;
            }

            stored.TryGetValue(slug, out var current);
            if (current is null && deleted.Contains(slug))
            {
                notes.Add($"'{slug}' is held by a deleted connector. Applying this erases that connector and its secrets, "
                          + "and creates a new one.");
            }

            var grants = showGrants ? await NextGrantsAsync(config, current, caller, ct) : new GrantOutcome(null, null);
            if (grants.Refusal is not null)
            {
                errors.Add($"'{slug}': {grants.Refusal}");
                continue;
            }

            if (!showGrants && config.AllowedFields is not null)
            {
                notes.Add($"'{slug}': allowed fields are planned only for callers who may manage connectors.");
            }

            var missing = (config.Secrets ?? []).Except(current?.SecretKeys ?? [], StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                notes.Add($"'{slug}' needs {string.Join(", ", missing)}, which this tenant does not hold. Set "
                          + $"{(missing.Count == 1 ? "it" : "them")} with PUT /api/connectors/{slug} after the apply.");
            }

            if (Plan(slug, config, current, document, grants.Entries, showGrants) is { } change)
            {
                changes.Add(change);
            }
        }

        changes.AddRange(stored.Keys.Where(slug => !desired.ContainsKey(slug)).Order(StringComparer.Ordinal).Select(slug => new ConfigChange
        {
            Key = slug, Kind = ConfigChangeKind.Destructive, Summary = $"delete connector '{slug}', which keeps the secrets it holds until it is erased",
        }));

        return new ConfigSectionPlan { Section = Section, Changes = changes, Errors = errors, Notes = notes };
    }

    public async Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken ct)
    {
        var errors = new List<string>();
        var actor = caller.Principal ?? new System.Security.Claims.ClaimsPrincipal();
        var actorName = caller.IsSystem ? $"config:{FileName()}" : null;

        await LockAllAsync(plan, ct);

        foreach (var change in plan.Changes)
        {
            var current = await session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == change.Key, ct);

            if (change.Desired is not { } document)
            {
                await DeleteAsync(current, actor, actorName, ct);
                continue;
            }

            if (Read(change.Key, document, errors) is not { } config)
            {
                continue;
            }

            if (current is null && change.Kind != ConfigChangeKind.Create)
            {
                // Planned as a change to a live connector, and it is not live now: deleted or erased
                // since. Creating it here would erase what a delete just kept.
                errors.Add($"'{change.Key}': the connector was deleted since this was planned. Plan again.");
                continue;
            }

            var grants = await NextGrantsAsync(config, current, caller, ct, locking: true);
            if (grants.Refusal is not null)
            {
                errors.Add($"'{change.Key}': {grants.Refusal}");
                continue;
            }

            var grantsBefore = current?.AllowedFields is null ? null : new List<string>(current.AllowedFields);
            if (current is null)
            {
                await ConnectorErasure.ReleaseDeletedSlugAsync(session, tenant.Slug, change.Key, actor, actorName, ct);
            }

            var secrets = current is null
                ? []
                : await session.Query<ConnectorSecret>().Where(s => s.ConnectorId == current.Id).ToListAsync(ct);
            var connector = current ?? new Connector { Id = Guid.NewGuid(), Slug = change.Key, CreatedAt = DateTime.UtcNow };
            var cleared = Cleared(config, current).ToHashSet(StringComparer.Ordinal);
            foreach (var secret in secrets.Where(s => cleared.Contains(s.Key)))
            {
                session.Delete(secret);
            }

            Assign(connector, config, cleared);
            connector.AllowedFields = grants.Entries;
            connector.UpdatedAt = DateTime.UtcNow;
            session.Store(connector);

            await ConnectorGate.AuditAsync(session, tenant.Slug, current is null ? "connector.created" : "connector.updated", connector, actor,
                extra: ConnectorGate.WithGrants(
                    cleared.Count > 0 ? new Dictionary<string, object> { ["secretsChanged"] = string.Join(", ", cleared.Select(k => $"{k} cleared")) } : null,
                    grantsBefore, connector.AllowedFields),
                ct: ct, actorName: actorName);
        }

        return errors;
    }

    /// <summary>
    /// Marked deleted with its secrets kept, as the delete route does, so a document that left a
    /// connector out by mistake can be put right with a restore.
    /// </summary>
    private async Task DeleteAsync(Connector? current, System.Security.Claims.ClaimsPrincipal actor, string? actorName, CancellationToken ct)
    {
        if (current is null) return;

        current.DeletedAt = DateTime.UtcNow;
        session.Store(current);
        await ConnectorGate.AuditAsync(session, tenant.Slug, "connector.deleted", current, actor,
            extra: ConnectorGate.WithGrants(null, current.AllowedFields, null), ct: ct, actorName: actorName);
    }

    /// <summary>
    /// Takes every lock the apply needs before it reads anything: the type locks of the grants the
    /// documents name, then the connector locks, each lowest name first. Two applies, or an apply
    /// and a route, then ask in one order and cannot wait on each other.
    /// </summary>
    private async Task LockAllAsync(ConfigSectionPlan plan, CancellationToken ct)
    {
        await ConnectorGrantRules.LockTypesAsync(session, plan.Changes.SelectMany(c => GrantsOf(c.Desired)), ct);
        foreach (var slug in plan.Changes.Select(c => c.Key).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            await ConnectorLock.TakeAsync(session, slug, ct);
        }
    }

    /// <summary>The allowedFields a document names, read the way the config reader binds them: any case, strings only.</summary>
    internal static IEnumerable<string> GrantsOf(JsonElement? document) =>
        document is { ValueKind: JsonValueKind.Object } d
            ? d.EnumerateObject()
                .Where(p => string.Equals(p.Name, "allowedFields", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array)
                .SelectMany(p => p.Value.EnumerateArray())
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
            : [];

    /// <summary>Copies the document's own fields onto the connector. The grant and the audit are the caller's.</summary>
    private static void Assign(Connector connector, ConnectorConfig config, HashSet<string> cleared)
    {
        connector.Name = config.Name!.Trim();
        connector.BaseUrl = config.BaseUrl!.Trim();
        connector.Auth = Enum.Parse<ConnectorAuth>(config.Auth!, ignoreCase: true);
        connector.Settings = config.Settings ?? [];
        connector.Enabled = config.Enabled;
        connector.ProbePath = string.IsNullOrWhiteSpace(config.ProbePath) ? "/" : config.ProbePath.Trim();
        connector.Inbound = config.Inbound is null
            ? null
            : new ConnectorInbound
            {
                Scheme = Enum.Parse<InboundWebhookScheme>(config.Inbound.Scheme!, ignoreCase: true).ToString(),
                AllowedEvents = ConnectorInboundConfig.Normalised(config.Inbound.Scheme, config.Inbound.AllowedEvents).AllowedEvents!,
            };
        connector.SecretKeys = connector.SecretKeys.Where(k => !cleared.Contains(k)).ToList();
    }

    /// <summary>
    /// The grant the connector holds after this document, or why it cannot be. A caller with no
    /// principal is the host applying a file: it skips the read right and nothing else.
    /// </summary>
    private Task<GrantOutcome> NextGrantsAsync(
        ConnectorConfig config, Connector? current, ConfigCaller caller, CancellationToken ct, bool locking = false) =>
        ConnectorGrantRules.NextAsync(
            session, sensitivity, caller, config.AllowedFields, current?.AllowedFields,
            current is not null && ConnectorOrigin.Moved(current.BaseUrl, config.BaseUrl), ct, locking ? session : null);

    /// <summary>The name of the file the host was configured to apply, for the audit actor.</summary>
    private string FileName() =>
        Path.GetFileName(configuration[barakoCMS.Data.SeedFile.Key] ?? string.Empty) is { Length: > 0 } name ? name : "seed";

    /// <summary>The document, checked the way the connector endpoints check a save, or null.</summary>
    private static ConnectorConfig? Read(string slug, JsonElement document, List<string> errors)
    {
        if (!SecretsAreNames(document))
        {
            errors.Add($"'{slug}': secrets is a list of the names of the secrets the connector holds. A configuration "
                       + $"document never carries a secret's value; set one with PUT /api/connectors/{slug}.");
            return null;
        }

        if (InboundCarriesSecret(document))
        {
            errors.Add($"'{slug}': inbound never carries a secret's value. A configuration document names the secrets "
                       + $"the connector holds; set it with PUT /api/connectors/{slug}.");
            return null;
        }

        if (ConfigJson.Read<ConnectorConfig>(slug, document, errors) is not { } config)
        {
            return null;
        }

        if (config.Inbound is null && (config.Secrets ?? []).Contains(ConnectorSecretKeys.InboundSecret, StringComparer.Ordinal))
        {
            errors.Add($"'{slug}': secrets lists {ConnectorSecretKeys.InboundSecret}, which belongs to the inbound section, "
                       + "and the document has none.");
            return null;
        }

        var problem = ConnectorRules.Check(new SaveConnectorRequest
        {
            Name = config.Name ?? string.Empty,
            Slug = slug,
            BaseUrl = config.BaseUrl ?? string.Empty,
            Auth = config.Auth ?? string.Empty,
            Settings = config.Settings ?? [],
            Enabled = config.Enabled,
            ProbePath = config.ProbePath ?? "/",
            Inbound = config.Inbound is null
                ? null
                : new SaveConnectorInbound { Scheme = config.Inbound.Scheme ?? string.Empty, AllowedEvents = config.Inbound.AllowedEvents },
        });
        if (problem is not null)
        {
            errors.Add($"'{slug}': {problem}");
            return null;
        }

        return config;
    }

    private static bool InboundCarriesSecret(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object
        && document.EnumerateObject()
            .Where(p => string.Equals(p.Name, "inbound", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
            .Any(p => p.Value.EnumerateObject().Any(q => string.Equals(q.Name, "secret", StringComparison.OrdinalIgnoreCase)));

    private static bool SecretsAreNames(JsonElement document) =>
        document.ValueKind != JsonValueKind.Object
        || !document.TryGetProperty("secrets", out var secrets)
        || secrets.ValueKind == JsonValueKind.Null
        || (secrets.ValueKind == JsonValueKind.Array && secrets.EnumerateArray().All(s => s.ValueKind == JsonValueKind.String));

    private static ConfigChange? Plan(
        string slug, ConnectorConfig config, Connector? current, JsonElement document, List<string>? grants, bool showGrants)
    {
        if (current is null)
        {
            return new ConfigChange
            {
                Key = slug, Kind = ConfigChangeKind.Create, Desired = document,
                Summary = $"create connector '{slug}' to {config.BaseUrl}",
                Details = [$"sends to {config.BaseUrl}"],
            };
        }

        var held = ConnectorConfig.Of(current).WithoutSecrets();
        var wanted = config.WithoutSecrets();
        var cleared = Cleared(config, current).ToList();
        var grantsChanged = showGrants && !ConnectorGrants.SetOf(current.AllowedFields).SetEquals(grants ?? []);
        if (ConfigJson.Same(held, wanted) && cleared.Count == 0 && !grantsChanged)
        {
            return null;
        }

        var details = new List<string>();
        if (!string.Equals(held.BaseUrl, wanted.BaseUrl, StringComparison.Ordinal))
        {
            details.Add($"base URL changes from {held.BaseUrl} to {wanted.BaseUrl}");
        }

        if (!ConfigJson.Same(held with { BaseUrl = null }, wanted with { BaseUrl = null }))
        {
            details.Add("name, auth, settings, probe path, inbound or enabled change");
        }

        if (grantsChanged)
        {
            details.Add($"allowed fields change from [{ConnectorGrants.Line(current.AllowedFields)}] to [{ConnectorGrants.Line(grants)}]");
        }

        details.AddRange(cleared.Select(k => $"secret {k} is cleared and has to be set again"));
        return new ConfigChange
        {
            Key = slug, Kind = cleared.Count > 0 ? ConfigChangeKind.Destructive : ConfigChangeKind.Change,
            Desired = document, Summary = $"change connector '{slug}'", Details = details,
        };
    }

    /// <summary>
    /// The held secrets an apply clears: those the document does not list, all of them when the base
    /// URL moves to another origin, and the client secret when the token URL changes.
    /// </summary>
    private static IEnumerable<string> Cleared(ConnectorConfig config, Connector? current)
    {
        if (current is null)
        {
            return [];
        }

        var listed = (config.Secrets ?? []).ToHashSet(StringComparer.Ordinal);
        var moved = !ConnectorOrigin.Same(current.BaseUrl, config.BaseUrl);
        var tokenUrl = config.Settings?.GetValueOrDefault(ConnectorSettingKeys.TokenUrl)?.Trim();
        var tokenMoved = !string.IsNullOrEmpty(tokenUrl)
                         && !string.Equals(current.Settings?.GetValueOrDefault(ConnectorSettingKeys.TokenUrl)?.Trim(), tokenUrl, StringComparison.Ordinal);

        return current.SecretKeys
            .Where(key => (moved && key != ConnectorSecretKeys.InboundSecret) || !listed.Contains(key) || (tokenMoved && key == ConnectorSecretKeys.ClientSecret))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }
}
