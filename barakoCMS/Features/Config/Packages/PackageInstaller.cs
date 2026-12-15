using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Test;
using barakoCMS.Features.Roles;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Config.Packages;

/// <summary>The answer to a plan or an install of a solution package, and the status it goes out with.</summary>
internal sealed record PackageRunResult(int StatusCode, PackageRunResponse Body);

/// <summary>
/// Plans and installs a solution package in the caller's tenant: reads the header, checks what the
/// file needs, and hands the rest to the config engine as a document, so a package is applied by the
/// code every config apply runs.
/// </summary>
/// <remarks>
/// <para>
/// Install writes the <see cref="TenantPackage"/> row and the <see cref="TenantPackageFile"/> it hashes
/// inside the engine's transaction, so a package is recorded if and only if its configuration was
/// applied. A tenant runs one solution package, and the same file again is answered without writing
/// anything. Another version of it is installed only when the request asks for an upgrade, which
/// <see cref="PackageUpgrade"/> carries out.
/// </para>
/// <para>
/// Configuration only. A section that holds data is refused, and so is a change to a platform role,
/// which every tenant shares, however the caller is allowed to make it from a config document.
/// </para>
/// </remarks>
internal sealed class PackageInstaller(
    ConfigEngine engine,
    IEnumerable<IConfigProvider> providers,
    IDocumentSession session,
    TenantContext tenant,
    ModuleCatalogue catalogue,
    PackageUpgrade upgrade,
    RequiredTests required,
    ModuleDataStepKinds? kinds = null)
{
    /// <summary>The most a solution package is, as canonical JSON. The request body cap is larger.</summary>
    public const int MaxBytes = 2 * 1024 * 1024;

    private const string UpgradeNote =
        "Plan this file: the plan says whether it can be installed as an upgrade, and if it can, send the upgrade object with the plan's token.";

    /// <summary>
    /// Plans <paramref name="document"/>. For another version of the package the tenant runs, the answer
    /// also holds how the file differs from the installed one (<paramref name="from"/> supplies that
    /// file for a record that has none kept, and <paramref name="resolutions"/> the choices an install
    /// would send, which the plan and its token then hold). Nothing is written.
    /// </summary>
    public async Task<PackageRunResult> PlanAsync(
        JsonElement document, JsonElement from, ConfigCaller caller, CancellationToken ct,
        IReadOnlyDictionary<string, string>? resolutions = null)
    {
        var prepared = await PrepareAsync(document, ct);
        if (prepared.Refusal is not null)
        {
            return prepared.Refusal;
        }

        var identity = prepared.Identity!;
        if (identity.State == PackageStates.None && await upgrade.StepErrorsAsync(prepared.Manifest!.DataSteps, prepared.Parsed!, caller, ct) is { Count: > 0 } tenantErrors)
        {
            return Refuse(400, identity, [.. tenantErrors]);
        }

        if (identity.State != PackageStates.OtherVersion)
        {
            if (resolutions is { Count: > 0 })
            {
                return Refuse(400, identity, "resolutions is for planning another version of the package a tenant runs. This file is not another version of the package this tenant runs.");
            }

            return from.ValueKind is JsonValueKind.Object
                ? Refuse(400, identity, "from is the file of the version a tenant runs, and it is for planning another version of that package. This file is not another version of the package this tenant runs.")
                : await RunEngineAsync(prepared, caller, apply: false, beforeCommit: null, ct);
        }

        if (await CheckRequirementsAsync(prepared, ct) is { } refused)
        {
            return refused;
        }

        return await upgrade.PlanAsync(TargetOf(prepared), from, resolutions, caller, ct);
    }

    private static UpgradeTarget TargetOf(Prepared prepared) =>
        new(prepared.Identity!, prepared.Stored!, prepared.Manifest!, prepared.Parsed!, prepared.Body, prepared.Canonical);

    /// <summary>
    /// Installs <paramref name="document"/>. Another version of the installed package is installed as an
    /// upgrade when <paramref name="upgradeOptions"/> is given, and refused as it always was when it is not.
    /// </summary>
    public async Task<PackageRunResult> InstallAsync(
        JsonElement document, string expectHash, ConfigCaller caller, CancellationToken ct, UpgradeOptions? upgradeOptions = null,
        bool? requireTests = null)
    {
        var prepared = await PrepareAsync(document, ct);
        if (prepared.Refusal is not null)
        {
            return await RecordRefusalAsync(prepared.Refusal, caller, ct);
        }

        var identity = prepared.Identity!;
        if (!string.Equals(expectHash, identity.Hash, StringComparison.OrdinalIgnoreCase))
        {
            return await RecordRefusalAsync(Refuse(409, identity,
                $"expectHash does not match this file, whose hash is {identity.Hash}. Nothing was applied. Plan it again, review the plan, then install with the hash the plan returned."), caller, ct, ContextOf(prepared));
        }

        if (identity.State == PackageStates.Same)
        {
            return new PackageRunResult(200, new PackageRunResponse { Package = identity });
        }

        if (identity.State == PackageStates.OtherVersion && upgradeOptions is not null)
        {
            return await UpgradeAsync(prepared, upgradeOptions, caller, requireTests, ct);
        }

        if (identity.State != PackageStates.None)
        {
            return await RecordRefusalAsync(Refuse(409, identity, StateMessage(identity.State, prepared.Stored!, prepared.Manifest!)), caller, ct, ContextOf(prepared));
        }

        if (upgradeOptions is not null)
        {
            return await RecordRefusalAsync(Refuse(409, identity,
                "upgrade is for another version of the package this tenant runs, and this tenant runs none. Install the file without upgrade."), caller, ct, ContextOf(prepared));
        }

        if (await upgrade.StepErrorsAsync(prepared.Manifest!.DataSteps, prepared.Parsed!, caller, ct) is { Count: > 0 } tenantErrors)
        {
            return await RecordRefusalAsync(Refuse(400, identity, [.. tenantErrors]), caller, ct, ContextOf(prepared));
        }

        return await RunEngineAsync(prepared, caller, apply: true, async (_, inTransaction, token) =>
        {
            await RecordAsync(inTransaction, prepared, caller, token);
            return [];
        }, ct, requireTests);
    }

    private async Task<PackageRunResult> UpgradeAsync(
        Prepared prepared, UpgradeOptions options, ConfigCaller caller, bool? requireTests, CancellationToken ct)
    {
        var target = TargetOf(prepared);
        return await CheckRequirementsAsync(prepared, ct) is { } refused
            ? await RecordRefusalAsync(refused, caller, ct, UpgradeAudit.Context(target))
            : await upgrade.InstallAsync(target, options, caller, tenant.Slug, ct, requireTests);
    }

    private async Task<PackageRunResult> RunEngineAsync(
        Prepared prepared, ConfigCaller caller, bool apply,
        CommitHook? beforeCommit, CancellationToken ct, bool? requireTests = null)
    {
        if (await CheckRequirementsAsync(prepared, ct) is { } refused)
        {
            return apply ? await RecordRefusalAsync(refused, caller, ct) : refused;
        }

        var gate = new RequiredTestsOutcome(null, null);
        if (apply && required.IsRequired(requireTests))
        {
            gate = await required.CheckAsync(prepared.Body, caller, allowDestructive: false, ct);
            if (gate.Refused is { } unmet)
            {
                return new PackageRunResult(unmet.StatusCode, new PackageRunResponse { Package = prepared.Identity, Plan = unmet.Response });
            }
        }

        var result = await engine.RunAsync(prepared.Body, caller, apply, allowDestructive: false, ct, beforeCommit);
        result.Response.Tests = gate.Tests;
        return new PackageRunResult(result.StatusCode, new PackageRunResponse { Package = prepared.Identity, Plan = result.Response });
    }

    private async Task<PackageRunResult?> CheckRequirementsAsync(Prepared prepared, CancellationToken ct)
    {
        var problems = PackageRequirements.Check(prepared.Manifest!.Requires, barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion(), ModuleFacts());
        problems.AddRange(await PlatformRoleProblemsAsync(prepared.Parsed!, ct));
        return problems.Count == 0 ? null : Refuse(400, prepared.Identity!, [.. problems]);
    }

    private List<ModuleFact> ModuleFacts() =>
        [.. catalogue.Entries.Select(e => new ModuleFact(e.Name, e.Enabled, e.PackageVersion))];

    /// <summary>
    /// A role or rule document that names a platform role. The role is shared by every tenant, so a
    /// file one tenant installs must not change it, whoever the caller is. The roles and rules a
    /// package leaves out are never removed, since install answers a plan holding a removal with 409.
    /// </summary>
    private async Task<List<string>> PlatformRoleProblemsAsync(ParsedConfig parsed, CancellationToken ct)
    {
        var named = new List<(string Role, string Key)>();
        if (parsed.Sections.TryGetValue("roles", out var roles))
        {
            named.AddRange(roles.Keys.Select(k => (k, k)));
        }

        if (parsed.Sections.TryGetValue("permissionRules", out var rules))
        {
            named.AddRange(rules.Keys.Where(k => k.LastIndexOf('/') > 0).Select(k => (k[..k.LastIndexOf('/')], k)));
        }

        if (named.Count == 0)
        {
            return [];
        }

        var stored = await RoleScope.ByNameAsync(session, tenant.Slug, ct);
        return [.. named.Where(n => stored.TryGetValue(n.Role, out var role) && role.IsPlatform)
            .Select(n => $"'{n.Key}': '{n.Role}' is a platform role every tenant shares, and a solution package does not change one.")];
    }

    private async Task<Prepared> PrepareAsync(JsonElement document, CancellationToken ct)
    {
        // First: text that is not valid Unicode (half of a surrogate pair) throws when the header is read.
        if (!PackageHash.TryCanonical(document, out var canonical))
        {
            return Prepared.Refused(Refuse(400, null, "The file holds text that is not valid Unicode."));
        }

        var size = Encoding.UTF8.GetByteCount(canonical);
        if (size > MaxBytes)
        {
            return Prepared.Refused(Refuse(400, null, $"A solution package is at most {MaxBytes / (1024 * 1024)} MiB as compact JSON, and this one is {size} bytes."));
        }

        var sections = providers.ToDictionary(p => p.Section, p => p.ExportsByDefault, StringComparer.Ordinal);
        var (manifest, errors) = PackageManifest.Parse(document, sections);
        if (manifest is null)
        {
            return Prepared.Refused(Refuse(400, null, [.. errors]));
        }

        var body = WithoutHeader(document);
        var parsed = ConfigDocument.Parse(body, engine.Sections);
        var named = new PackageIdentity { Name = manifest.Name, Version = manifest.Version, Hash = PackageHash.Of(canonical), DataSteps = DataStepCount(manifest) };
        var hash = named.Hash;
        if (parsed.Errors.Count > 0)
        {
            return Prepared.Refused(Refuse(400, named, [.. parsed.Errors]));
        }

        var stored = await session.LoadAsync<TenantPackage>(TenantPackage.SingletonId, ct);
        var identity = new PackageIdentity
        {
            Name = manifest.Name,
            Version = manifest.Version,
            Hash = hash,
            State = PackageStates.Of(stored, manifest.Name, manifest.Version, hash),
            DataSteps = named.DataSteps,
        };

        // The same file again was accepted once, and an upgrade checks the steps it lists once it has the installed file.
        if (identity.State is not (PackageStates.Same or PackageStates.OtherVersion) && DataStepRules.Check(manifest.DataSteps, parsed, null, kinds) is { Count: > 0 } stepErrors)
        {
            return Prepared.Refused(Refuse(400, identity, [.. stepErrors]));
        }

        return new Prepared(null, manifest, identity, stored, body, parsed, canonical);
    }

    private static int? DataStepCount(PackageManifest manifest) => manifest.DataSteps.Count == 0 ? null : manifest.DataSteps.Count;

    /// <summary>The document with its <c>package</c> header taken off, as the engine reads a document.</summary>
    private static JsonElement WithoutHeader(JsonElement document)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.EnumerateObject().Where(p => p.Name != ConfigDocument.PackageKey))
            {
                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(stream.ToArray());
    }

    private async Task RecordAsync(IDocumentSession inTransaction, Prepared prepared, ConfigCaller caller, CancellationToken ct)
    {
        var manifest = prepared.Manifest!;
        var userId = Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : (Guid?)null;
        var username = caller.Principal?.FindFirst("Username")?.Value;

        // Insert, not Store: Store would replace the row of an install that won the race.
        inTransaction.Insert(new TenantPackage
        {
            Name = manifest.Name,
            Version = manifest.Version,
            Title = manifest.Title,
            Hash = prepared.Identity!.Hash,
            Requires = manifest.Requires,
            CoreVersionAtInstall = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion(),
            Sections = [.. prepared.Parsed!.Sections.Keys.Order(StringComparer.Ordinal)],
            InstalledAt = DateTime.UtcNow,
            InstalledById = userId,
            InstalledBy = username,
        });

        // Store, not Insert: the record's Insert is what a racing install fails on, and it rolls this back with it.
        inTransaction.Store(new TenantPackageFile { Json = prepared.Canonical, Sha256 = prepared.Identity.Hash });

        await AuditLog.RecordAsync(inTransaction, tenant.Slug, "package.installed", userId, username,
            targetType: nameof(TenantPackage), targetId: TenantPackage.SingletonId.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["name"] = manifest.Name,
                ["version"] = manifest.Version,
                ["hash"] = prepared.Identity.Hash,
            }, ct: ct);
    }

    /// <summary>Who the refused file is and what the tenant runs, for the refusal entry: a name, versions and a digest, never a value from the file.</summary>
    private static Dictionary<string, object> ContextOf(Prepared prepared)
    {
        var context = new Dictionary<string, object>
        {
            ["package"] = prepared.Identity!.Name,
            ["version"] = prepared.Identity.Version,
            ["hash"] = prepared.Identity.Hash,
        };
        if (prepared.Stored is not null)
        {
            context["fromPackage"] = prepared.Stored.Name;
            context["fromVersion"] = prepared.Stored.Version;
        }

        return context;
    }

    /// <summary>
    /// An install refused before the engine ran is recorded the way the engine records a refused apply,
    /// with the same fields: its status and how many errors it holds, and no value from the file.
    /// </summary>
    private async Task<PackageRunResult> RecordRefusalAsync(
        PackageRunResult result, ConfigCaller caller, CancellationToken ct, IReadOnlyDictionary<string, object>? context = null)
    {
        var userId = Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : (Guid?)null;
        var metadata = new Dictionary<string, object>
        {
            ["status"] = result.StatusCode,
            ["sections"] = string.Empty,
            ["errors"] = result.Body.Plan.Errors.Count,
            ["refusals"] = 0,
            ["conflicts"] = 0,
            ["destructive"] = 0,
        };
        foreach (var (key, value) in context ?? new Dictionary<string, object>())
        {
            metadata[key] = value;
        }

        await AuditLog.RecordAsync(session, tenant.Slug, "config.refused", userId, caller.Principal?.FindFirst("Username")?.Value,
            metadata: metadata, ct: ct);
        await session.SaveChangesAsync(ct);
        return result;
    }

    private static string StateMessage(string state, TenantPackage stored, PackageManifest manifest) => state switch
    {
        PackageStates.OtherPackage =>
            $"This tenant runs solution package '{stored.Name}' {stored.Version}, and a tenant runs one.",
        PackageStates.OtherVersion =>
            $"This tenant runs '{stored.Name}' {stored.Version}, and this file is {manifest.Version}. {UpgradeNote}",
        _ => $"This tenant runs '{stored.Name}' {stored.Version}, and this file is the same version with other content, which is not the version that was installed.",
    };

    private static PackageRunResult Refuse(int status, PackageIdentity? identity, params string[] errors) =>
        new(status, new PackageRunResponse { Package = identity, Plan = new ConfigPlanResponse { Errors = [.. errors] } });

    private sealed record Prepared(
        PackageRunResult? Refusal, PackageManifest? Manifest, PackageIdentity? Identity, TenantPackage? Stored,
        JsonElement Body, ParsedConfig? Parsed, string Canonical)
    {
        public static Prepared Refused(PackageRunResult refusal) => new(refusal, null, null, null, default, null, string.Empty);
    }
}
