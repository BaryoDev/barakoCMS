using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Connectors;
using barakoCMS.Features.ContentType;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using Marten;

namespace barakoCMS.Features.Config;

/// <summary>What a plan or an apply answered, and the status it is answered with.</summary>
internal sealed record ConfigRunResult(int StatusCode, ConfigPlanResponse Response);

/// <summary>
/// Work an apply stages into its own transaction once the document is applied. It gets the scope the
/// transaction runs in and the session enlisted in it, and answers why the apply must not commit, or
/// nothing.
/// </summary>
internal delegate Task<IReadOnlyList<string>> CommitHook(IServiceProvider scope, IDocumentSession session, CancellationToken ct);

/// <summary>
/// Export, plan and apply over every registered <see cref="IConfigProvider"/>, in the caller's
/// tenant.
/// </summary>
/// <remarks>
/// <para>
/// A plan and an apply are the same run. Each section is planned, then applied inside one
/// transaction, so the next section is planned against what the ones before it leave: a workflow is
/// checked against the content type the same document creates. The transaction commits only for an
/// apply that nothing refused, and is rolled back for a plan, so a plan cannot write anything.
/// </para>
/// <para>
/// The tenant is the request's. Every provider reads and writes through the scoped session the
/// batch runner opens for that tenant, and nothing here takes a tenant as input.
/// </para>
/// </remarks>
internal sealed class ConfigEngine(
    IEnumerable<IConfigProvider> providers,
    ICallerCapabilities capabilities,
    IContentBatchRunner runner,
    IDocumentSession session,
    TenantContext tenant,
    IPermissionResolver permissions,
    barakoCMS.Infrastructure.OpenApi.DeliveryDocumentCache deliveryDocuments)
{
    public IReadOnlyList<string> Sections => Ordered(providers).Select(p => p.Section).ToList();

    public async Task<ConfigExportResponse> ExportAsync(
        ConfigCaller caller, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var response = await ReadAsync(caller, only, ct);

        await AuditLog.RecordAsync(session, tenant.Slug, "config.exported", UserId(caller), Username(caller),
            metadata: new Dictionary<string, object>
            {
                ["sections"] = string.Join(", ", response.Sections.Keys),
                ["withheld"] = string.Join(", ", response.Withheld),
            }, ct: ct);
        await session.SaveChangesAsync(ct);

        return response;
    }

    /// <summary>
    /// What <see cref="ExportAsync"/> returns, read in the caller's scope and with no audit entry, for a caller that
    /// writes its own (a configuration test copies the tenant's configuration and records one entry for the test).
    /// </summary>
    internal async Task<ConfigExportResponse> ReadAsync(
        ConfigCaller caller, IReadOnlyCollection<string>? only, CancellationToken ct)
    {
        var response = new ConfigExportResponse { ExportedAt = DateTime.UtcNow };

        foreach (var provider in Ordered(providers))
        {
            if (only is null ? !provider.ExportsByDefault : !only.Contains(provider.Section))
            {
                continue;
            }

            if (!await HoldsAsync(caller, provider.ReadCapability, ct))
            {
                response.Withheld.Add(provider.Section);
                continue;
            }

            if (await provider.ExportAsync(caller, ct) is not { } export)
            {
                continue;
            }

            response.Sections[provider.Section] = ConfigJson.ToElement(ConfigJson.Sorted(export.Documents));
            if (export.Gaps.Count > 0)
            {
                response.Gaps[provider.Section] = export.Gaps.ToList();
            }
        }

        return response;
    }

    /// <summary>The sections this host knows, in the order they run.</summary>
    internal IReadOnlyList<IConfigProvider> Providers => Ordered(providers).ToList();

    /// <summary>The document read as this server reads it, with the sections this host knows.</summary>
    internal ParsedConfig Parse(JsonElement document) => ConfigDocument.Parse(document, Sections);

    /// <summary>
    /// What a plan of <paramref name="parsed"/> would refuse this caller: each section asks for the capability a plan
    /// asks for. Nothing is staged.
    /// </summary>
    internal Task<List<string>> PlanRefusalsAsync(ParsedConfig parsed, ConfigCaller caller, CancellationToken ct) =>
        MissingCapabilitiesAsync(parsed, caller, apply: false, ct);

    /// <summary>
    /// What an apply of <paramref name="parsed"/> would refuse this caller. An apply asks a section for its write
    /// capability, where <see cref="PlanRefusalsAsync"/> asks for the read one. Nothing is staged.
    /// </summary>
    internal Task<List<string>> ApplyRefusalsAsync(ParsedConfig parsed, ConfigCaller caller, CancellationToken ct) =>
        MissingCapabilitiesAsync(parsed, caller, apply: true, ct);

    /// <summary>
    /// Applies <paramref name="document"/> as the host, every change allowed, in the scope of a scratch tenant, where it is
    /// committed with the tenant and removed with it. Writes no entry to the audit log of the caller.
    /// </summary>
    internal Task<ConfigRunResult> ApplyOverlayAsync(JsonElement document, CancellationToken ct) =>
        RunUnauditedAsync(document, ConfigCaller.System, apply: true, allowDestructive: true, skipDestructive: false, ct);

    /// <summary>
    /// Plans <paramref name="document"/>, and with <paramref name="apply"/> commits it when nothing is
    /// refused and every destructive change is allowed by <paramref name="allowDestructive"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <paramref name="beforeCommit"/> is staged into the same transaction once the document is applied,
    /// and runs only when the apply commits, even for a document the tenant already matches. A failure
    /// in it rolls the whole apply back, and so does an answer with errors: nothing is committed and
    /// the answer is 409, with the errors it gave.
    /// </para>
    /// <para>
    /// <paramref name="stagedCheck"/> sees the plan the apply staged, once nothing else stands in its way,
    /// and answers why it must not commit, or null. Then nothing is committed and the answer is 409.
    /// <paramref name="refusalContext"/> is written into the <c>config.refused</c> entry of an apply that
    /// was not committed.
    /// </para>
    /// <para>
    /// <paramref name="rewrittenTypes"/> names types whose entries <paramref name="beforeCommit"/> rewrites.
    /// An apply takes their exclusive type lock, with the locks of the <c>contentTypes</c> section in one
    /// order, whether or not the document changes them, as a field change does. A plan takes none.
    /// </para>
    /// </remarks>
    public async Task<ConfigRunResult> RunAsync(
        JsonElement document, ConfigCaller caller, bool apply, bool allowDestructive, CancellationToken ct,
        CommitHook? beforeCommit = null,
        Func<ConfigPlanResponse, string?>? stagedCheck = null,
        IReadOnlyDictionary<string, object>? refusalContext = null,
        IReadOnlyList<string>? rewrittenTypes = null)
    {
        var result = await RunUnauditedAsync(document, caller, apply, allowDestructive, skipDestructive: false, ct, beforeCommit, stagedCheck, rewrittenTypes);
        if (apply && !result.Response.Applied)
        {
            await RecordRefusalAsync(caller, result, refusalContext, ct);
        }

        return result;
    }

    /// <summary>
    /// Applies <paramref name="document"/> as the host, for a seed file: a section the host cannot apply
    /// and every destructive change are skipped and named, and the rest is applied.
    /// </summary>
    /// <returns>The run, and a line for each section and change skipped.</returns>
    public async Task<(ConfigRunResult Result, List<string> Skipped)> ApplyAsHostAsync(JsonElement document, CancellationToken ct)
    {
        var skipped = new List<string>();
        var hostOnly = new System.Text.Json.Nodes.JsonObject();
        foreach (var property in document.EnumerateObject())
        {
            if (Ordered(providers).FirstOrDefault(p => p.Section == property.Name) is { AppliesAsHost: false })
            {
                skipped.Add($"{property.Name}: written for a signed-in caller, so it is applied with POST /api/config/apply");
                continue;
            }

            hostOnly[property.Name] = System.Text.Json.Nodes.JsonNode.Parse(property.Value.GetRawText());
        }

        var result = await RunUnauditedAsync(
            JsonSerializer.SerializeToElement(hostOnly), ConfigCaller.System, apply: true, allowDestructive: false, skipDestructive: true, ct);
        if (!result.Response.Applied)
        {
            await RecordRefusalAsync(ConfigCaller.System, result, null, ct);
        }

        skipped.AddRange(result.Response.Sections.SelectMany(s => s.Notes.Where(n => n.StartsWith(SkippedPrefix, StringComparison.Ordinal))
            .Select(n => $"{s.Section}: {n[SkippedPrefix.Length..]}")));
        return (result, skipped);
    }

    internal const string SkippedPrefix = "Skipped as destructive: ";

    private async Task<ConfigRunResult> RunUnauditedAsync(
        JsonElement document, ConfigCaller caller, bool apply, bool allowDestructive, bool skipDestructive, CancellationToken ct,
        CommitHook? beforeCommit = null,
        Func<ConfigPlanResponse, string?>? stagedCheck = null,
        IReadOnlyList<string>? rewrittenTypes = null)
    {
        var parsed = ConfigDocument.Parse(document, Sections);
        if (parsed.Errors.Count > 0)
        {
            return new ConfigRunResult(400, new ConfigPlanResponse { Errors = parsed.Errors.ToList() });
        }

        var missing = await MissingCapabilitiesAsync(parsed, caller, apply, ct);
        if (missing.Count > 0)
        {
            return new ConfigRunResult(403, new ConfigPlanResponse { Refusals = missing });
        }

        var writable = await WritableSectionsAsync(parsed, caller, ct);
        ConfigPlanResponse? response = null;
        try
        {
            response = await runner.RunAsync(
                (scope, token) => RunInScopeAsync(scope, parsed, writable, caller, (apply, allowDestructive, skipDestructive, beforeCommit, stagedCheck, rewrittenTypes), token), ct);
        }
        catch (Exception ex) when (IsCommitConflict(ex))
        {
            return new ConfigRunResult(409, new ConfigPlanResponse { Errors = [CommitConflict] });
        }
        finally
        {
            // Whether or not it committed, and when the commit itself failed too. A committed apply
            // changed roles, rules or deliverable types, and cached answers predate it. A plan or a
            // refused apply staged them in a transaction it rolled back, and a decision cached while
            // they were staged would keep granting what was never stored.
            if (response is null || response.Sections.Any(s => s.Changes.Count > 0))
            {
                // Deployment wide, and a scratch tenant has no user whose decision could be cached under its slug.
                if (!ScratchTenants.IsScratch(tenant.Slug))
                {
                    permissions.InvalidateAllPermissions();
                }

                deliveryDocuments.Invalidate(tenant.Slug);
            }
        }

        return new ConfigRunResult(StatusFor(response, apply, allowDestructive), response);
    }

    private const string CommitConflict =
        "Something this document changes was changed by another write while it was applied, so nothing was. Plan again.";

    /// <summary>
    /// A write the commit found changed underneath it: an entry appended to since it was read, a
    /// document saved since it was loaded, a name taken in the meantime, or a wait on another apply's
    /// type locks that Postgres ended as a deadlock.
    /// </summary>
    internal static bool IsCommitConflict(Exception ex) =>
        ex is StaleContentException
        || (ex is JasperFx.DocumentAlreadyExistsException exists && exists.DocType == typeof(Packages.TenantPackage))
        || ex is Packages.PackageMovedException
        || ConcurrencyConflict.Is(ex)
        || ex.GetType().Name.Contains("UnexpectedMaxEventId", StringComparison.Ordinal)
        || HasSqlState(ex, UniqueViolation)
        || HasSqlState(ex, DeadlockDetected);

    /// <summary>An apply that wrote nothing is recorded too, with why, the way a refused route call shows in the log.</summary>
    internal async Task RecordRefusalAsync(
        ConfigCaller caller, ConfigRunResult result, IReadOnlyDictionary<string, object>? context, CancellationToken ct)
    {
        var response = result.Response;
        var metadata = new Dictionary<string, object>
        {
            ["status"] = result.StatusCode,
            ["sections"] = string.Join(", ", response.Sections.Select(s => s.Section)),
            ["errors"] = response.Errors.Count + response.Sections.Sum(s => s.Errors.Count),
            ["refusals"] = response.Refusals.Count + response.Sections.Sum(s => s.Refusals.Count),
            ["conflicts"] = response.Sections.Sum(s => s.Conflicts.Count),
            ["destructive"] = response.Sections.Sum(s => s.Changes.Count(c => c.Kind == ConfigChangeResponse.DestructiveKind)),
        };
        foreach (var (key, value) in context ?? new Dictionary<string, object>())
        {
            metadata[key] = value;
        }

        await AuditLog.RecordAsync(session, tenant.Slug, "config.refused", UserId(caller), Username(caller), metadata: metadata, ct: ct);
        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The sections this caller may also write. Only those are staged while planning: a caller who may
    /// read a section and not write it gets its plan without its write path ever running.
    /// </summary>
    private async Task<HashSet<string>> WritableSectionsAsync(ParsedConfig parsed, ConfigCaller caller, CancellationToken ct)
    {
        var writable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in Ordered(providers).Where(p => parsed.Sections.ContainsKey(p.Section)))
        {
            if (await HoldsAsync(caller, provider.WriteCapability, ct))
            {
                writable.Add(provider.Section);
            }
        }

        return writable;
    }

    internal static int StatusFor(ConfigPlanResponse response, bool apply, bool allowDestructive)
    {
        if (!apply)
        {
            return 200;
        }

        if (response.HasRefusals)
        {
            return 403;
        }

        if (response.HasConflicts)
        {
            return 409;
        }

        if (response.HasSectionErrors)
        {
            return 400;
        }

        if (response.Errors.Count > 0)
        {
            // Nothing else stood in the way, so a check of the staged plan declined it.
            return 409;
        }

        return response.HasDestructiveChanges && !allowDestructive ? 409 : 200;
    }

    private async Task<ContentBatchOutcome<ConfigPlanResponse>> RunInScopeAsync(
        IServiceProvider scope, ParsedConfig parsed, IReadOnlySet<string> writable, ConfigCaller caller,
        (bool Apply, bool AllowDestructive, bool SkipDestructive, CommitHook? BeforeCommit,
            Func<ConfigPlanResponse, string?>? StagedCheck, IReadOnlyList<string>? RewrittenTypes) options,
        CancellationToken ct)
    {
        var (apply, allowDestructive, skipDestructive, beforeCommit, stagedCheck, rewrittenTypes) = options;
        var scoped = scope.GetRequiredService<IDocumentSession>();
        if (apply && rewrittenTypes is { Count: > 0 })
        {
            // Before anything is read, with the locks of the content types section in the same order, so an
            // apply that rewrites entries of a type its file leaves as it is cannot meet another the wrong way round.
            parsed.Sections.TryGetValue("contentTypes", out var types);
            await FieldChanges.LockPlanAsync(scoped, TypeLockPlan.ForDocuments(types, rewrittenTypes), ct);
        }

        var before = await PublicDeliveryAudience.PairsAsync(scoped, ct);
        var plans = await PlanAndStageAsync(scope, scoped, parsed, writable, caller, skipDestructive, ct);
        await AddAudienceErrorsAsync(plans, scoped, before, ct);

        var response = new ConfigPlanResponse { Sections = plans.Select(ConfigSectionPlanResponse.From).ToList() };
        var commit = apply
                     && !response.HasRefusals
                     && !response.HasSectionErrors
                     && !response.HasConflicts
                     && (allowDestructive || !response.HasDestructiveChanges);
        if (commit && stagedCheck?.Invoke(response) is { } declined)
        {
            response.Errors.Add(declined);
            commit = false;
        }

        if (commit && !response.IsEmpty)
        {
            var slug = scope.GetRequiredService<TenantContext>().Slug;
            await AuditLog.RecordAsync(scoped, slug, "config.applied", UserId(caller), Username(caller),
                metadata: AuditMetadata(response), ct: ct);
            await scoped.SaveChangesAsync(ct);
        }

        if (commit && beforeCommit is not null)
        {
            var hookErrors = await beforeCommit(scope, scoped, ct);
            if (hookErrors.Count > 0)
            {
                response.Errors.AddRange(hookErrors);
                commit = false;
            }
            else
            {
                await scoped.SaveChangesAsync(ct);
            }
        }

        response.Applied = commit;
        return new ContentBatchOutcome<ConfigPlanResponse>(response, commit);
    }

    /// <summary>
    /// A document must not leave a role reading part of a type that is publicly deliverable, whichever
    /// section made it so. Compared with the pairs before, so one already there does not block the apply.
    /// </summary>
    private static async Task AddAudienceErrorsAsync(
        List<ConfigSectionPlan> plans, IDocumentSession scoped, HashSet<(string Role, string Type)> before, CancellationToken ct)
    {
        if (plans.All(p => p.Changes.Count == 0))
        {
            return;
        }

        var errors = PublicDeliveryAudience.NewPairErrors(before, await PublicDeliveryAudience.PairsAsync(scoped, ct));
        if (errors.Count > 0)
        {
            plans.Add(new ConfigSectionPlan { Section = "publicDelivery", Errors = errors });
        }
    }

    /// <summary>
    /// The type locks a document needs from more than one section, taken in name order before any
    /// section plans. The <c>siteSettings</c> section writes the <c>site</c> entry, so it asks for that
    /// type's shared lock when it applies, after <c>contentTypes</c> has taken its own locks lowest
    /// name first. The <c>connectors</c> section asks for the exclusive lock of every type its grants
    /// name, and for <c>site</c> that would follow the shared one. So <c>site</c> is asked for here, in
    /// one plan with the types' own: exclusive when any connector's grants name it, shared otherwise.
    /// Every lock of the apply is then asked for in one order, and <c>site</c> is never held shared
    /// and then asked for exclusive.
    /// </summary>
    /// <remarks>
    /// Empty for a document with no <c>siteSettings</c>. Empty too for one the section refuses before
    /// it locks anything, a <c>contentTypes</c> section over
    /// <see cref="ContentTypeConfigProvider.MaxPerApply"/> types, and for a plan over
    /// <see cref="MaxUpFrontLocks"/> names. Each section then locks as it did before this plan existed.
    /// The other types a connector's grants name are left to the connectors section, which locks them
    /// itself. The grants are only scanned for the <c>site</c> type, which takes no lock, so there is
    /// no limit on how many are read.
    /// </remarks>
    internal static IReadOnlyList<TypeLock> UpFrontLocks(ParsedConfig parsed)
    {
        if (!parsed.Sections.ContainsKey(SiteSettingsSection))
        {
            return [];
        }

        var types = parsed.Sections.TryGetValue(TypesSection, out var documents) ? documents : null;
        if (types is { Count: > ContentTypeConfigProvider.MaxPerApply })
        {
            return [];
        }

        var site = barakoCMS.Features.Site.ShareLinks.ShareLinkKeys.SiteType;
        var grantsOnSite = parsed.Sections.TryGetValue(ConnectorsSection, out var connectors)
            && connectors.Values.Any(c => ConnectorConfigProvider.GrantsOf(c).Any(
                g => ConnectorGrants.TryParse(g, out var type, out _) && barakoCMS.Core.ContentTypeName.Same(type, site)));
        var plan = TypeLockPlan.For(
            (types?.Keys ?? []).Concat(grantsOnSite ? [site] : []),
            (types?.Values.SelectMany(TypeLockPlan.SourcesOf) ?? []).Append(site));

        // Rollup sources are not capped, so a plan can pass the bound. It then takes no lock up front
        // and each section locks late, as before: at worst the apply answers 409 with nothing written.
        return plan.Count > MaxUpFrontLocks ? [] : plan;
    }

    /// <summary>The most names the up-front plan holds: the types a document may name and <c>site</c>.</summary>
    internal const int MaxUpFrontLocks = ContentTypeConfigProvider.MaxPerApply + 1;

    private const string SiteSettingsSection = "siteSettings";
    private const string TypesSection = "contentTypes";
    private const string ConnectorsSection = "connectors";

    /// <summary>
    /// Each section planned and then staged, in order, until one is refused or fails. The ones after
    /// it are still planned, against what was staged before it, so one review shows every problem.
    /// </summary>
    private static async Task<List<ConfigSectionPlan>> PlanAndStageAsync(
        IServiceProvider scope, IDocumentSession scoped, ParsedConfig parsed, IReadOnlySet<string> writable,
        ConfigCaller caller, bool skipDestructive, CancellationToken ct)
    {
        var plans = new List<ConfigSectionPlan>();
        var staging = true;

        await FieldChanges.LockPlanAsync(scoped, UpFrontLocks(parsed), ct);

        foreach (var provider in Ordered(scope.GetServices<IConfigProvider>()).Where(p => parsed.Sections.ContainsKey(p.Section)))
        {
            var plan = await provider.PlanAsync(parsed.Sections[provider.Section], caller, ct);
            if (skipDestructive)
            {
                plan = WithoutDestructive(plan);
            }
            staging &= plan.Errors.Count == 0 && plan.Refusals.Count == 0 && plan.Conflicts.Count == 0;
            if (staging && plan.Changes.Count > 0 && !writable.Contains(provider.Section))
            {
                // Skipped on its own: the sections after it are still staged, planned as if its
                // changes were not made.
                plans.Add(WithNote(plan, UnstagedNote));
                continue;
            }

            var aborted = false;
            if (staging && plan.Changes.Count > 0)
            {
                var failures = (await provider.ApplyAsync(plan, caller, ct)).ToList();
                if (failures.Count == 0 && await SaveAsync(scoped, ct) is { } conflict)
                {
                    // The database refused the save, which aborts the transaction, so nothing after
                    // this can be read in it.
                    failures.Add(conflict);
                    aborted = true;
                }

                if (failures.Count > 0)
                {
                    staging = false;
                    plan = new ConfigSectionPlan
                    {
                        Section = plan.Section,
                        Changes = plan.Changes,
                        Errors = [.. plan.Errors, .. failures],
                        Refusals = plan.Refusals,
                        Conflicts = plan.Conflicts,
                        Notes = plan.Notes,
                    };
                }
            }

            plans.Add(plan);
            if (aborted)
            {
                break;
            }
        }

        return plans;
    }

    private const string UnstagedNote =
        "Planned and not staged, since this caller cannot write this section, so the sections after it are planned as if these changes were not made.";

    private static ConfigSectionPlan WithNote(ConfigSectionPlan plan, string note) => new()
    {
        Section = plan.Section,
        Changes = plan.Changes,
        Errors = plan.Errors,
        Refusals = plan.Refusals,
        Conflicts = plan.Conflicts,
        Notes = [.. plan.Notes, note],
    };

    /// <summary>The plan without its destructive changes, each named in a note instead.</summary>
    private static ConfigSectionPlan WithoutDestructive(ConfigSectionPlan plan) => new()
    {
        Section = plan.Section,
        Changes = plan.Changes.Where(c => c.Kind != ConfigChangeKind.Destructive).ToList(),
        Errors = plan.Errors,
        Refusals = plan.Refusals,
        Conflicts = plan.Conflicts,
        Notes = [.. plan.Notes, .. plan.Changes.Where(c => c.Kind == ConfigChangeKind.Destructive).Select(c => SkippedPrefix + c.Summary)],
    };

    /// <summary>Saves what a section staged, or says why the database refused it.</summary>
    private static async Task<string?> SaveAsync(IDocumentSession scoped, CancellationToken ct)
    {
        try
        {
            await scoped.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            return "Another write took a name this section uses at the same time. Plan again.";
        }
    }

    private async Task<List<string>> MissingCapabilitiesAsync(
        ParsedConfig parsed, ConfigCaller caller, bool apply, CancellationToken ct)
    {
        var missing = new List<string>();

        foreach (var provider in Ordered(providers).Where(p => parsed.Sections.ContainsKey(p.Section)))
        {
            if (!provider.PlanShowsStoredValues)
            {
                // A plan holds only the caller's document, so it shows nothing the caller did not send:
                // a plan takes either capability, and an apply takes the write one.
                if (apply
                    ? !await HoldsAsync(caller, provider.WriteCapability, ct)
                    : !await HoldsAsync(caller, provider.ReadCapability, ct) && !await HoldsAsync(caller, provider.WriteCapability, ct))
                {
                    missing.Add(apply
                        ? $"The '{provider.Section}' section needs the '{provider.WriteCapability}' capability, which this caller is missing."
                        : $"The '{provider.Section}' section needs the '{provider.ReadCapability}' or '{provider.WriteCapability}' capability, which this caller is missing.");
                }

                continue;
            }

            var needed = apply ? new[] { provider.ReadCapability, provider.WriteCapability } : [provider.ReadCapability];
            foreach (var capability in needed.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!await HoldsAsync(caller, capability, ct))
                {
                    missing.Add($"The '{provider.Section}' section needs the '{capability}' capability, which this caller is missing.");
                }
            }
        }

        return missing;
    }

    private async Task<bool> HoldsAsync(ConfigCaller caller, string capability, CancellationToken ct) =>
        caller.Principal is not { } principal || await capabilities.HoldsAsync(principal, capability, ct);

    private static IEnumerable<IConfigProvider> Ordered(IEnumerable<IConfigProvider> all) =>
        all.OrderBy(p => p.Order).ThenBy(p => p.Section, StringComparer.Ordinal);

    private static Dictionary<string, object> AuditMetadata(ConfigPlanResponse response)
    {
        var changes = response.Sections.SelectMany(s => s.Changes).ToList();
        return new Dictionary<string, object>
        {
            ["sections"] = string.Join(", ", response.Sections.Where(s => s.Changes.Count > 0).Select(s => s.Section)),
            ["created"] = changes.Count(c => c.Kind == "create"),
            ["changed"] = changes.Count(c => c.Kind == "change"),
            ["destructive"] = changes.Count(c => c.Kind == ConfigChangeResponse.DestructiveKind),
        };
    }

    private static Guid? UserId(ConfigCaller caller) =>
        Guid.TryParse(caller.Principal?.FindFirst("UserId")?.Value, out var id) ? id : null;

    private static string? Username(ConfigCaller caller) =>
        caller.IsSystem ? "system" : caller.Principal!.FindFirst("Username")?.Value;

    private const string UniqueViolation = "23505";

    private const string DeadlockDetected = "40P01";

    private static bool IsUniqueViolation(Exception? ex) => HasSqlState(ex, UniqueViolation);

    private static bool HasSqlState(Exception? ex, string sqlState)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgres && postgres.SqlState == sqlState)
            {
                return true;
            }
        }

        return false;
    }
}
