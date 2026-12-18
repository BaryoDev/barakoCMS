using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config.Test;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Jobs;
using Marten;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// The write side of an upgrade. It builds the same effective document the plan does, with the request's
/// resolutions put in, and has the engine apply it in one transaction that commits only when the plan it
/// stages is the one the request names. The record, the kept file and the audit entry are written in that
/// transaction, so an upgrade is recorded if and only if it was applied.
/// </summary>
/// <remarks>
/// <para>
/// Consent: the token a plan returns covers the engine's plan of the effective document, the items with
/// the choice made for each, and both hashes. A plan asked for with the resolutions an install will send
/// has the token that install takes as <c>expectPlan</c>. The install computes it again from the plan its
/// own transaction stages, so a destructive change is allowed only if it is in the plan the caller reviewed,
/// and a staged plan that differs from it gets a 409 and nothing is applied.
/// </para>
/// <para>
/// What is compared is the staged plan against the agreed one. The items, and the reading of which
/// documents the tenant edited since install, are made before the transaction from the tenant as it was
/// then. An edit that lands in between and leaves the text of the staged plan the same (a role's
/// description, for example) is not seen, and the new file's value replaces it.
/// </para>
/// <para>
/// Races: the row is versioned by the store, and the hook reads it again inside the transaction and
/// requires it to be the record the upgrade started from. Two upgrades of one tenant both read the old
/// row, and the one that writes second fails at the write, which rolls it back. A delete of the record,
/// or another upgrade, that commits first leaves a row that is not the old one or no row, and the upgrade
/// is refused. Edits to a document the upgrade changes meet the engine's own checks (a changed document, a
/// type lock, a name taken) and answer 409 as they do for any apply, and an edit before the install that
/// changes the text of the staged plan does not match the token.
/// </para>
/// </remarks>
internal sealed partial class PackageUpgrade
{
    public async Task<PackageRunResult> InstallAsync(
        UpgradeTarget to, UpgradeOptions options, ConfigCaller caller, string tenantSlug, CancellationToken ct, bool? requireTests = null)
    {
        var context = UpgradeAudit.Context(to);
        var (refusal, loaded) = await CheckAsync(to, options, caller, ct);
        if (refusal is not null)
        {
            return await UpgradeAudit.RefusedAsync(session, tenantSlug, caller, refusal, context, ct);
        }

        var built = await BuildAsync(to, loaded!, options.Resolutions, caller, ct);
        if (built.Failed is not null)
        {
            return await UpgradeAudit.RefusedAsync(session, tenantSlug, caller, built.Failed, context, ct);
        }

        if (UpgradeResolutions.Open(built.Items) is { Count: > 0 } open)
        {
            var undecided = Answer(to.Identity, 409, new ConfigPlanResponse { Errors = [Undecided(open)], Sections = built.Plan.Sections }, BlockOf(to, loaded!.Source, built));
            return await UpgradeAudit.RefusedAsync(session, tenantSlug, caller, undecided, context, ct);
        }

        if (built.DataSteps is { } counted && DataStepPlan.Blockers(counted) is { Count: > 0 } blockers)
        {
            var tooMany = Answer(to.Identity, 409, Errors([.. blockers.Select(b => $"{b} Nothing was applied.")]), BlockOf(to, loaded!.Source, built));
            return await UpgradeAudit.RefusedAsync(session, tenantSlug, caller, tooMany, context, ct);
        }

        return await CommitAsync(to, options, built, loaded!.Source, caller, tenantSlug, context, requireTests, ct);
    }

    /// <summary>What must hold before the tenant is read: the direction, a file to compare with, and the caller's reach.</summary>
    private async Task<(PackageRunResult? Refusal, LoadedFile? Loaded)> CheckAsync(
        UpgradeTarget to, UpgradeOptions options, ConfigCaller caller, CancellationToken ct)
    {
        if (DirectionOf(to.Stored.Version, to.Manifest.Version) == UpgradeDirections.Downgrade)
        {
            return (Answer(to.Identity, 409, Errors(
                $"A downgrade is not supported: this tenant runs '{to.Stored.Name}' {to.Stored.Version}, and this file is the older {to.Manifest.Version}. Nothing was applied."), null), null);
        }

        var loaded = await LoadInstalledAsync(to, options.From, ct, "upgrade.from");
        if (loaded.Refusal is not null)
        {
            return (loaded.Refusal, null);
        }

        if (loaded.Installed is null)
        {
            return (Answer(to.Identity, 409, Errors(
                $"This tenant's record keeps no file of {to.Stored.Version}, so there is nothing to compare {to.Manifest.Version} with. Send the file that was installed as upgrade.from. Nothing was applied."), null), null);
        }

        if (await MissingAsync(loaded.Installed.Parsed, to.Parsed, caller, write: true, ct) is { Count: > 0 } missing)
        {
            return (Answer(to.Identity, 403, new ConfigPlanResponse { Refusals = missing }, null), null);
        }

        var steps = await ListingAsync(to, loaded.Installed.Manifest, loaded.Installed.Parsed, upgrade: true, caller, ct);
        return DataStepPlan.Refusal(steps) is { } errors
            ? (Answer(to.Identity, 400, Errors(errors), null), null)
            : (null, loaded);
    }

    private async Task<PackageRunResult> CommitAsync(
        UpgradeTarget to, UpgradeOptions options, Built built, string baseline, ConfigCaller caller, string tenantSlug,
        IReadOnlyDictionary<string, object> context, bool? requireTests, CancellationToken ct)
    {
        string? Staged(ConfigPlanResponse staged) =>
            string.Equals(PackageUpgradeToken.Compute(staged.Sections, built.Items, to.Stored.Hash, to.Identity.Hash, built.DataSteps), options.ExpectPlan, StringComparison.OrdinalIgnoreCase)
                ? null
                : StaleToken;

        var by = Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : Guid.Empty;
        var gate = new RequiredTestsOutcome(null, null);
        if (required.IsRequired(requireTests))
        {
            gate = await required.CheckAsync(UpgradeBody.Of(built.Effective), caller, options.AllowDestructive, ct, context);
            if (gate.Refused is { } refused)
            {
                return Answer(to.Identity, refused.StatusCode, refused.Response, refused.StatusCode == 409 ? BlockOf(to, baseline, built) : null);
            }
        }

        var run = await engine.RunAsync(
            UpgradeBody.Of(built.Effective), caller, apply: true, options.AllowDestructive, ct,
            (scope, inTransaction, token) => RunStepsAndRecordAsync(scope, inTransaction, to, built, caller, tenantSlug, by, token), Staged, context,
            DataStepRun.TypesOf(built.Listed ?? []));
        run.Response.Tests = gate.Tests;
        return Answer(to.Identity, run.StatusCode, run.Response, run.StatusCode is 200 or 409 ? BlockOf(to, baseline, built) : null);
    }

    private const string StaleToken =
        "expectPlan is not the plan this install stages: the tenant changed since that plan, or the file or the resolutions are not the ones it was made for. Nothing was applied. Plan again with the same resolutions.";

    private static string Undecided(List<UpgradeItem> open)
    {
        var listed = string.Join(", ", open.OrderBy(i => i.Section, StringComparer.Ordinal).ThenBy(i => i.Key, StringComparer.Ordinal)
            .Take(20).Select(i => $"{i.Section}/{i.Key}"));
        return $"{open.Count} item(s) need a decision and resolutions has none for them: {listed}{(open.Count > 20 ? ", ..." : string.Empty)}. Nothing was applied. Plan the file to see what each choice does, then send them.";
    }

    /// <summary>
    /// What the upgrade did, in counts: from the plan the token covers, and from the choices. A document kept
    /// is one the tenant holds that the package did not change, or one a resolution kept.
    /// </summary>
    private static Dictionary<string, object> UpgradedMetadata(UpgradeTarget to, Built built, DataStepOutcome steps)
    {
        var changes = built.Plan.Sections.SelectMany(s => s.Changes).ToList();
        var metadata = new Dictionary<string, object>
        {
            ["name"] = to.Identity.Name,
            ["fromPackage"] = to.Stored.Name,
            ["fromVersion"] = to.Stored.Version,
            ["toVersion"] = to.Identity.Version,
            ["fromHash"] = to.Stored.Hash,
            ["hash"] = to.Identity.Hash,
            ["created"] = changes.Count(c => c.Kind == "create"),
            ["changed"] = changes.Count(c => c.Kind == "change"),
            ["removed"] = built.Items.Count(i => i.Outcome == UpgradeOutcomes.Removed || i.Resolution == ResolutionRules.Remove),
            ["kept"] = built.Kept.Values.Sum() + built.Items.Count(i => i.Resolution == ResolutionRules.Keep),
            ["overwritten"] = built.Items.Count(i => i.Resolution == ResolutionRules.Overwrite),
            ["destructive"] = changes.Count(c => c.Kind == ConfigChangeResponse.DestructiveKind),
            ["resolutions"] = built.Items.Count(i => i.Resolution is not null),
        };

        // Counts only, and only for an upgrade that ran steps, so one without is recorded as it always was.
        if (steps.Steps > 0)
        {
            metadata["dataSteps"] = steps.Steps;
            metadata["entriesChanged"] = steps.Entries;
        }

        return metadata;
    }

    private static ConfigPlanResponse Errors(params string[] errors) => new() { Errors = [.. errors] };

    /// <summary>
    /// Runs the data steps the upgrade lists, then writes the record, the kept file and the audit entry, in the
    /// engine's transaction. A step that cannot run answers why, and the engine rolls the upgrade back.
    /// </summary>
    private async Task<IReadOnlyList<string>> RunStepsAndRecordAsync(
        IServiceProvider scope, IDocumentSession inTransaction, UpgradeTarget to, Built built, ConfigCaller caller, string tenantSlug,
        Guid by, CancellationToken ct)
    {
        var steps = await DataStepRun.RunAsync(
            scope, inTransaction, built.Listed ?? [], built.DataSteps ?? [], AppliedTypes(built), by, DataStepRun.Budget, ct);
        if (steps.Errors.Count > 0)
        {
            return steps.Errors;
        }

        await RecordAsync(inTransaction, to, built, steps, caller, tenantSlug, ct);
        return [];
    }

    /// <summary>
    /// The normalized names of the types the apply of this upgrade takes the exclusive lock of for the file's own
    /// <c>contentTypes</c> section, and checks for a field change running. A step's type that the file leaves as
    /// it is, or that the tenant changed, is not among them: the apply locks it for the steps (see
    /// <see cref="ConfigEngine"/>) and the runner checks it.
    /// </summary>
    private static HashSet<string> AppliedTypes(Built built) => built.Effective.TryGetValue("contentTypes", out var documents)
        ? [.. TypeLockPlan.ForDocuments(documents).Where(l => l.Exclusive).Select(l => l.Name)]
        : [];

    /// <summary>
    /// Writes the record, the kept file and the audit entry, in the engine's transaction. The record is
    /// read again here and has to be the one the upgrade started from; it is updated in place, so who
    /// installed it and when stay, and the store's version check fails the write of a loser.
    /// </summary>
    private async Task RecordAsync(
        IDocumentSession inTransaction, UpgradeTarget to, Built built, DataStepOutcome steps, ConfigCaller caller, string tenantSlug, CancellationToken ct)
    {
        var row = await inTransaction.LoadAsync<TenantPackage>(TenantPackage.SingletonId, ct);
        if (row is null || row.Name != to.Stored.Name || row.Version != to.Stored.Version || row.Hash != to.Stored.Hash)
        {
            throw new PackageMovedException();
        }

        var userId = Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : (Guid?)null;
        var username = caller.Principal?.FindFirst("Username")?.Value;
        var manifest = to.Manifest;

        row.PreviousVersion = row.Version;
        row.Version = manifest.Version;
        row.Title = manifest.Title;
        row.Hash = to.Identity.Hash;
        row.Requires = manifest.Requires;
        row.CoreVersionAtInstall = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion();
        row.Sections = [.. to.Parsed.Sections.Keys.Order(StringComparer.Ordinal)];
        row.UpgradedAt = DateTime.UtcNow;
        row.UpgradedById = userId;
        row.UpgradedBy = username;

        // Update, not Store: a record that was deleted meanwhile is not written back. The store reports it,
        // like a changed version, as a concurrency failure, which the engine answers as 409.
        inTransaction.Update(row);
        inTransaction.Store(new TenantPackageFile { Json = to.Canonical, Sha256 = to.Identity.Hash });
        await AuditLog.RecordAsync(inTransaction, tenantSlug, "package.upgraded", userId, username,
            targetType: nameof(TenantPackage), targetId: TenantPackage.SingletonId.ToString(),
            metadata: UpgradedMetadata(to, built, steps), ct: ct);

        await inTransaction.SaveChangesAsync(ct);
    }
}

/// <summary>The record an upgrade started from is not the record in the store any more, or is gone.</summary>
internal sealed class PackageMovedException()
    : Exception("The solution package record changed while the upgrade was applied.");

/// <summary>
/// The audit entries of an upgrade. A name, a version and a hash are safe to write: the header rules bound
/// the first two, and the hash is a digest the record already holds. Nothing of the file or of a secret is.
/// </summary>
internal static class UpgradeAudit
{
    /// <summary>What a refusal of an upgrade says about it, so an operator can tell the package and the attempt.</summary>
    public static Dictionary<string, object> Context(UpgradeTarget to) => new()
    {
        ["package"] = to.Identity.Name,
        ["version"] = to.Identity.Version,
        ["hash"] = to.Identity.Hash,
        ["fromPackage"] = to.Stored.Name,
        ["fromVersion"] = to.Stored.Version,
    };

    /// <summary>An upgrade refused before the engine applied anything is recorded as the engine records a refused apply, with the same fields.</summary>
    public static async Task<PackageRunResult> RefusedAsync(
        IDocumentSession session, string tenantSlug, ConfigCaller caller, PackageRunResult result,
        IReadOnlyDictionary<string, object> context, CancellationToken ct)
    {
        var plan = result.Body.Plan;
        var metadata = new Dictionary<string, object>
        {
            ["status"] = result.StatusCode,
            ["sections"] = string.Join(", ", plan.Sections.Select(s => s.Section)),
            ["errors"] = plan.Errors.Count + plan.Sections.Sum(s => s.Errors.Count),
            ["refusals"] = plan.Refusals.Count + plan.Sections.Sum(s => s.Refusals.Count),
            ["conflicts"] = plan.Sections.Sum(s => s.Conflicts.Count),
            ["destructive"] = plan.Sections.Sum(s => s.Changes.Count(c => c.Kind == ConfigChangeResponse.DestructiveKind)),
        };
        foreach (var (key, value) in context)
        {
            metadata[key] = value;
        }

        var userId = Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : (Guid?)null;
        await AuditLog.RecordAsync(session, tenantSlug, "config.refused", userId, caller.Principal?.FindFirst("Username")?.Value,
            metadata: metadata, ct: ct);
        await session.SaveChangesAsync(ct);
        return result;
    }
}
