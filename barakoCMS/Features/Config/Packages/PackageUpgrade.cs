using System.Text;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Services;
using Marten;

namespace barakoCMS.Features.Config.Packages;

/// <summary>The file a plan of another version is asked about, already read and checked.</summary>
internal sealed record UpgradeTarget(
    PackageIdentity Identity, TenantPackage Stored, PackageManifest Manifest, ParsedConfig Parsed, JsonElement Body);

/// <summary>
/// The read only plan of an upgrade: a three way view of the file the tenant installed (A), the file in
/// the request (B) and what the tenant holds now, built by handing the config engine an effective
/// document, so no provider changes and nothing is written.
/// </summary>
/// <remarks>
/// <para>
/// Two engine runs, both rolled back: A planned against the tenant says which of A's documents the
/// tenant changed, and the effective document planned says what the upgrade would do. The tenant's own
/// documents are read through the batch runner's scoped sessions, for the caller's tenant, and nothing
/// here takes a tenant as input. The file of A comes from this tenant's record, or from the caller, who
/// is trusted with nothing but a file whose hash is the one the record holds.
/// </para>
/// </remarks>
internal sealed class PackageUpgrade(
    ConfigEngine engine,
    IEnumerable<IConfigProvider> providers,
    IContentBatchRunner runner,
    ICallerCapabilities capabilities,
    IDocumentSession session)
{
    /// <summary>The most notes an answer holds. Anything past it is counted in one last line.</summary>
    public const int MaxNotes = 50;

    public async Task<PackageRunResult> PlanAsync(UpgradeTarget to, JsonElement from, ConfigCaller caller, CancellationToken ct)
    {
        var loaded = await LoadInstalledAsync(to, from, ct);
        if (loaded.Refusal is not null)
        {
            return loaded.Refusal;
        }

        var block = new UpgradeBlock
        {
            FromVersion = to.Stored.Version,
            FromHash = to.Stored.Hash,
            ToVersion = to.Manifest.Version,
            Direction = DirectionOf(to.Stored.Version, to.Manifest.Version),
            Baseline = loaded.Source,
        };
        var notes = new List<string>(loaded.Notes);

        if (loaded.Installed is null)
        {
            // Nothing to compare with: the plan is the plain diff of the file, and an upgrade is not offered.
            var plain = await engine.RunAsync(to.Body, caller, apply: false, allowDestructive: false, ct);
            block.Notes = Bounded(notes);
            return Answer(to.Identity, plain.StatusCode, plain.Response, plain.StatusCode == 200 ? block : null);
        }

        return await ThreeWayAsync(to, loaded.Installed, block, notes, caller, ct);
    }

    private async Task<PackageRunResult> ThreeWayAsync(
        UpgradeTarget to, InstalledFile installed, UpgradeBlock block, List<string> notes, ConfigCaller caller, CancellationToken ct)
    {
        if (await MissingReadAsync(installed.Parsed, to.Parsed, caller, ct) is { Count: > 0 } missing)
        {
            return Answer(to.Identity, 403, new ConfigPlanResponse { Refusals = missing }, null);
        }

        var held = await ExportAsync(caller, to.Parsed.Sections.Keys.ToHashSet(StringComparer.Ordinal), ct);
        var drift = await DriftAsync(installed.Parsed, to.Parsed, caller, ct);
        notes.AddRange(drift.Notes);

        var effective = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
        var items = new List<UpgradeItem>();
        foreach (var section in InOrder(to.Parsed.Sections.Keys))
        {
            var classified = UpgradeClassifier.Classify(
                section,
                installed.Parsed.Sections.GetValueOrDefault(section) ?? new Dictionary<string, JsonElement>(),
                to.Parsed.Sections[section],
                held.GetValueOrDefault(section) ?? new Dictionary<string, JsonElement>(),
                drift.View);
            effective[section] = classified.Effective;
            items.AddRange(classified.Items);
            block.Kept[section] = classified.Kept;
        }

        var run = await engine.RunAsync(UpgradeBody.Of(effective), caller, apply: false, allowDestructive: false, ct);
        if (run.StatusCode != 200)
        {
            return Answer(to.Identity, run.StatusCode, run.Response, null);
        }

        Describe(items, run.Response, drift.Changes, to.Stored.Version);
        notes.AddRange(Notes(to, installed, run.Response, items));
        block.Items = items;
        block.Notes = Bounded(notes);
        block.Token = PackageUpgradeToken.Compute(run.Response.Sections, items, block.FromHash, to.Identity.Hash);
        return Answer(to.Identity, 200, run.Response, block);
    }

    /// <summary>
    /// The installed file, from this tenant's record or from the caller. A file the caller supplies is
    /// untrusted: it counts against the package limit, its hash has to be the one this tenant's record
    /// holds, and it is read by the code that reads <c>document</c>.
    /// </summary>
    private async Task<LoadedFile> LoadInstalledAsync(UpgradeTarget to, JsonElement from, CancellationToken ct)
    {
        var file = await session.LoadAsync<TenantPackageFile>(TenantPackageFile.SingletonId, ct);
        var recorded = file is not null && file.Sha256 == to.Stored.Hash && PackageHash.Of(file.Json) == to.Stored.Hash;
        var supplied = from.ValueKind == JsonValueKind.Object;

        if (recorded && supplied)
        {
            return LoadedFile.Refused(to, "from is for a record that keeps no file. This tenant's record keeps the file it installed, so leave from out.");
        }

        if (recorded)
        {
            var (read, notes) = Read(JsonSerializer.Deserialize<JsonElement>(file!.Json));
            return read.Errors.Count == 0
                ? new LoadedFile(null, UpgradeBaselines.Recorded, read.File, notes)
                : LoadedFile.Missing([$"The installed file cannot be read by this server any more: {read.Errors[0]}"]);
        }

        if (!supplied)
        {
            return LoadedFile.Missing([]);
        }

        if (!PackageHash.TryCanonical(from, out var canonical))
        {
            return LoadedFile.Refused(to, "from holds text that is not valid Unicode.");
        }

        var size = Encoding.UTF8.GetByteCount(canonical);
        if (size > PackageInstaller.MaxBytes)
        {
            return LoadedFile.Refused(to, $"from is at most {PackageInstaller.MaxBytes / (1024 * 1024)} MiB as compact JSON, and this one is {size} bytes.");
        }

        var hash = PackageHash.Of(canonical);
        if (!string.Equals(hash, to.Stored.Hash, StringComparison.Ordinal))
        {
            return LoadedFile.Refused(to, $"from is not the file this tenant installed. Its hash is {hash}, and the record holds {to.Stored.Hash}.");
        }

        var (parsed, suppliedNotes) = Read(from);
        return parsed.Errors.Count == 0
            ? new LoadedFile(null, UpgradeBaselines.Supplied, parsed.File, suppliedNotes)
            : LoadedFile.Refused(to, [.. parsed.Errors.Select(e => $"from cannot be read: {e}")]);
    }

    /// <summary>The installed file as the engine reads a document, without a section this server no longer knows.</summary>
    private (ReadFile Read, List<string> Notes) Read(JsonElement root)
    {
        var notes = new List<string>();
        var (manifest, errors) = PackageManifest.Parse(root, providers.ToDictionary(p => p.Section, p => p.ExportsByDefault, StringComparer.Ordinal));
        if (manifest is null)
        {
            return (new ReadFile(null, errors), notes);
        }

        var known = engine.Sections.ToHashSet(StringComparer.Ordinal);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject().Where(p => p.Name != ConfigDocument.PackageKey))
            {
                if (ConfigDocument.MetadataKeys.Contains(property.Name) || known.Contains(property.Name))
                {
                    property.WriteTo(writer);
                }
                else
                {
                    notes.Add($"The installed file has a '{property.Name}' section, which this server does not know any more, so it is not compared.");
                }
            }

            writer.WriteEndObject();
        }

        var parsed = ConfigDocument.Parse(JsonSerializer.Deserialize<JsonElement>(stream.ToArray()), engine.Sections);
        return (new ReadFile(parsed.Errors.Count == 0 ? new InstalledFile(manifest, parsed) : null, [.. parsed.Errors]), notes);
    }

    /// <summary>The read capability each section of either file asks for, said for the ones this caller is missing.</summary>
    private async Task<List<string>> MissingReadAsync(ParsedConfig installed, ParsedConfig incoming, ConfigCaller caller, CancellationToken ct)
    {
        var named = installed.Sections.Keys.Concat(incoming.Sections.Keys).ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var provider in providers.Where(p => named.Contains(p.Section)).OrderBy(p => p.Order).ThenBy(p => p.Section, StringComparer.Ordinal))
        {
            if (caller.Principal is { } principal && !await capabilities.HoldsAsync(principal, provider.ReadCapability, ct))
            {
                missing.Add($"The '{provider.Section}' section needs the '{provider.ReadCapability}' capability, which this caller is missing.");
            }
        }

        return missing;
    }

    /// <summary>
    /// The tenant's documents of these sections as they are stored, read in a transaction that is rolled
    /// back. Not <see cref="ConfigEngine.ExportAsync"/>, which writes an audit entry.
    /// </summary>
    private Task<Dictionary<string, IReadOnlyDictionary<string, JsonElement>>> ExportAsync(
        ConfigCaller caller, IReadOnlySet<string> sections, CancellationToken ct) =>
        runner.RunAsync<Dictionary<string, IReadOnlyDictionary<string, JsonElement>>>(async (scope, token) =>
        {
            var exported = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
            foreach (var provider in scope.GetServices<IConfigProvider>().Where(p => sections.Contains(p.Section)))
            {
                if (await provider.ExportAsync(caller, token) is { } export)
                {
                    exported[provider.Section] = export.Documents;
                }
            }

            return new ContentBatchOutcome<Dictionary<string, IReadOnlyDictionary<string, JsonElement>>>(exported, Commit: false);
        }, ct);

    /// <summary>
    /// A plan of the installed file against the tenant, for the sections both files carry: a document
    /// of it that the plan would change is one the tenant changed, or removed, since install.
    /// </summary>
    private async Task<DriftRun> DriftAsync(ParsedConfig installed, ParsedConfig incoming, ConfigCaller caller, CancellationToken ct)
    {
        var shared = installed.Sections.Keys.Where(incoming.Sections.ContainsKey).ToList();
        if (shared.Count == 0)
        {
            return new DriftRun(UpgradeDrift.None, new Dictionary<(string Section, string Key), ConfigChangeResponse>(), []);
        }

        var run = await engine.RunAsync(
            UpgradeBody.Of(shared.ToDictionary(s => s, s => installed.Sections[s], StringComparer.Ordinal)),
            caller, apply: false, allowDestructive: false, ct);

        var notes = new List<string>();
        var changed = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var untrusted = new HashSet<string>(StringComparer.Ordinal);
        var changes = new Dictionary<(string Section, string Key), ConfigChangeResponse>();

        if (run.StatusCode != 200)
        {
            untrusted.UnionWith(shared);
            notes.Add("The installed file could not be planned against this tenant, so each document in the sections both files carry is treated as changed here.");
        }
        else
        {
            foreach (var section in run.Response.Sections.Where(s => shared.Contains(s.Section)))
            {
                var problem = section.Errors.Concat(section.Conflicts).Concat(section.Refusals).FirstOrDefault();
                if (problem is not null)
                {
                    untrusted.Add(section.Section);
                    notes.Add($"'{section.Section}' could not be compared with the installed file ({problem}), so each document in it is treated as changed here.");
                    continue;
                }

                changed[section.Section] = section.Changes.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var change in section.Changes)
                {
                    changes[(section.Section, change.Key)] = change;
                }
            }
        }

        return new DriftRun(new UpgradeDrift(changed, untrusted), changes, notes);
    }

    /// <summary>Gives each item the words of the plan's own change for it, or says what is to be decided.</summary>
    private static void Describe(
        List<UpgradeItem> items, ConfigPlanResponse plan,
        IReadOnlyDictionary<(string Section, string Key), ConfigChangeResponse> drift, string fromVersion)
    {
        foreach (var item in items)
        {
            var change = plan.Sections.Where(s => s.Section == item.Section).SelectMany(s => s.Changes)
                .FirstOrDefault(c => string.Equals(c.Key, item.Key, StringComparison.OrdinalIgnoreCase));
            item.Summary = change?.Summary ?? Sentence(item);
            item.Details = [.. change?.Details ?? []];

            if (item.NeedsResolution && drift.TryGetValue((item.Section, item.Key), out var edit))
            {
                item.Details = [$"To match {fromVersion} again: {edit.Summary}", .. edit.Details];
            }
        }
    }

    private static string Sentence(UpgradeItem item) => item.Outcome switch
    {
        UpgradeOutcomes.Created => $"The package adds '{item.Key}'.",
        UpgradeOutcomes.Changed => $"The package changes '{item.Key}'.",
        UpgradeOutcomes.Removed => $"The package no longer has '{item.Key}', so it is removed.",
        UpgradeOutcomes.Orphaned => $"The package no longer has '{item.Key}', and a package never removes a {Noun(item.Section)}, so it stays.",
        _ => item.Change switch
        {
            UpgradeChanges.Added => $"The package adds '{item.Key}', and this tenant already holds one that differs. Keep it or replace it.",
            UpgradeChanges.Removed => $"The package no longer has '{item.Key}', and it was changed here since install. Keep it or remove it.",
            _ => $"The package changes '{item.Key}', and it was changed here since install. Keep it or replace it.",
        },
    };

    private static string Noun(string section) => section switch
    {
        "contentTypes" => "content type",
        "roles" => "role",
        "numbering" => "numbering rule",
        "siteSettings" => "site setting",
        _ => "document",
    };

    /// <summary>What a reviewer should know that is not an item: what the files say about themselves, and what the plan does beyond them.</summary>
    private static List<string> Notes(UpgradeTarget to, InstalledFile installed, ConfigPlanResponse plan, List<UpgradeItem> items)
    {
        var notes = new List<string>();
        if (!string.Equals(installed.Manifest.Title, to.Manifest.Title, StringComparison.Ordinal))
        {
            notes.Add($"The title is '{installed.Manifest.Title}' in {to.Stored.Version} and '{to.Manifest.Title}' in {to.Manifest.Version}. Check this is the same package.");
        }

        if (!string.Equals(installed.Manifest.Description, to.Manifest.Description, StringComparison.Ordinal))
        {
            notes.Add($"The description is not the same in {to.Stored.Version} and {to.Manifest.Version}. Check this is the same package.");
        }

        notes.AddRange(installed.Parsed.Sections.Keys.Where(s => !to.Parsed.Sections.ContainsKey(s)).Order(StringComparer.Ordinal)
            .Select(s => $"'{s}' is in {to.Stored.Version} and not in {to.Manifest.Version}, and a section a file leaves out is not touched."));

        if (plan.Sections.Any(s => s.Section == "workflows" && s.Changes.Any(c => c.Kind != ConfigChangeResponse.DestructiveKind)))
        {
            notes.Add("A workflow this upgrade creates or changes is saved as the person who applies it, so a scheduled one runs as them afterwards.");
        }

        // A change the plan holds for a key no item stands behind: something the tenant holds that a section could not hand back.
        var listed = items.Where(i => i.Outcome is UpgradeOutcomes.Created or UpgradeOutcomes.Changed or UpgradeOutcomes.Removed)
            .Select(i => (i.Section, Key: i.Key.ToUpperInvariant())).ToHashSet();
        notes.AddRange(plan.Sections.SelectMany(s => s.Changes.Where(c => !listed.Contains((s.Section, c.Key.ToUpperInvariant())))
                .Select(c => $"The plan also changes '{s.Section}/{c.Key}', which neither file names: {c.Summary}. It could not be kept as it is.")));
        return notes;
    }

    private static List<string> Bounded(List<string> notes) => notes.Count <= MaxNotes
        ? notes
        : [.. notes.Take(MaxNotes - 1), $"{notes.Count - MaxNotes + 1} more notes are not listed."];

    private static string DirectionOf(string installed, string incoming) =>
        SemVer.TryParse(installed, out var a, out _) && SemVer.TryParse(incoming, out var b, out _) && b.CompareTo(a) < 0
            ? UpgradeDirections.Downgrade
            : UpgradeDirections.Upgrade;

    private IEnumerable<string> InOrder(IEnumerable<string> sections)
    {
        var order = providers.ToDictionary(p => p.Section, p => p.Order, StringComparer.Ordinal);
        return sections.OrderBy(s => order.GetValueOrDefault(s)).ThenBy(s => s, StringComparer.Ordinal);
    }

    private static PackageRunResult Answer(PackageIdentity identity, int status, ConfigPlanResponse plan, UpgradeBlock? upgrade) =>
        new(status, new PackageRunResponse { Package = identity, Plan = plan, Upgrade = upgrade });

    private sealed record InstalledFile(PackageManifest Manifest, ParsedConfig Parsed);

    private sealed record ReadFile(InstalledFile? File, List<string> Errors);

    private sealed record DriftRun(
        UpgradeDrift View, IReadOnlyDictionary<(string Section, string Key), ConfigChangeResponse> Changes, List<string> Notes);

    private sealed record LoadedFile(PackageRunResult? Refusal, string Source, InstalledFile? Installed, List<string> Notes)
    {
        public static LoadedFile Missing(List<string> notes) => new(null, UpgradeBaselines.Missing, null, notes);

        public static LoadedFile Refused(UpgradeTarget to, params string[] errors) =>
            new(Answer(to.Identity, 400, new ConfigPlanResponse { Errors = [.. errors] }, null), UpgradeBaselines.Missing, null, []);
    }
}

/// <summary>A configuration document written from sections, as the engine reads one.</summary>
internal static class UpgradeBody
{
    public static JsonElement Of(IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> sections)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", ConfigDocument.CurrentVersion);
            foreach (var (section, documents) in sections)
            {
                writer.WriteStartObject(section);
                foreach (var (key, document) in documents)
                {
                    writer.WritePropertyName(key);
                    document.WriteTo(writer);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return JsonSerializer.Deserialize<JsonElement>(stream.ToArray());
    }
}
