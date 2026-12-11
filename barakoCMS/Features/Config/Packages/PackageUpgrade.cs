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
/// Three engine runs, all rolled back: A planned against the tenant says which of A's documents the
/// tenant changed, B planned against the tenant says which the tenant already holds as B has them and
/// what replacing one would do, and the effective document planned says what the upgrade would do. The tenant's own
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

        // Four reads, each its own snapshot (the tenant's documents, then a plan of each of the two files, then
        // the plan of the effective document), after the record and its file on the request session. A write
        // between two of them gives a plan that mixes states, and nothing binds them here. The install side,
        // which this plan does not include, has to plan again inside its own transaction before it applies.
        var from = Respelled(installed.Parsed, to.Parsed);
        var held = AlignHeld(
            await ExportAsync(caller, to.Parsed.Sections.Keys.ToHashSet(StringComparer.Ordinal), ct), from, to.Parsed.Sections);
        var drift = await ReadPlanAsync(
            from.Keys.Where(to.Parsed.Sections.ContainsKey).ToList(), from, held, "installed file", DriftEffect, caller, ct);
        var target = await ReadPlanAsync(to.Parsed.Sections.Keys.ToList(), to.Parsed.Sections, held, "new file", TargetEffect, caller, ct);
        notes.AddRange(drift.Notes);
        notes.AddRange(target.Notes);

        var effective = new Dictionary<string, IReadOnlyDictionary<string, JsonElement>>(StringComparer.Ordinal);
        var items = new List<UpgradeItem>();
        foreach (var section in InOrder(to.Parsed.Sections.Keys))
        {
            var classified = UpgradeClassifier.Classify(
                section,
                from.GetValueOrDefault(section) ?? new Dictionary<string, JsonElement>(),
                to.Parsed.Sections[section],
                held.GetValueOrDefault(section) ?? new Dictionary<string, JsonElement>(),
                drift.View,
                target.View);
            effective[section] = classified.Effective;
            items.AddRange(classified.Items);
            block.Kept[section] = classified.Kept;
        }

        var run = await engine.RunAsync(UpgradeBody.Of(effective), caller, apply: false, allowDestructive: false, ct);
        if (run.StatusCode != 200)
        {
            return Answer(to.Identity, run.StatusCode, run.Response, null);
        }

        var described = Describe(items, run.Response, target.Changes, drift.Changes, to.Stored.Version);
        foreach (var dropped in items.Except(described))
        {
            block.Kept[dropped.Section]++;
        }

        notes.AddRange(Notes(to, installed, run.Response, described));
        block.Items = described;
        block.Notes = Bounded(notes);
        block.Token = PackageUpgradeToken.Compute(run.Response.Sections, described, block.FromHash, to.Identity.Hash);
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

    /// <summary>
    /// The read capability each section of either file asks for, said for the ones this caller is missing.
    /// Checked before anything of the tenant is read: the engine checks a section only when it plans it, and
    /// by then the tenant's documents of every section the new file names have been exported.
    /// </summary>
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

    /// <summary>The tenant's documents of each section a file names, under the keys the two files use.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> AlignHeld(
        Dictionary<string, IReadOnlyDictionary<string, JsonElement>> exported,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> installed,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> incoming) =>
        exported.ToDictionary(
            e => e.Key,
            e => UpgradeKeys.Align(
                e.Key,
                (installed.GetValueOrDefault(e.Key)?.Keys ?? []).Concat(incoming.GetValueOrDefault(e.Key)?.Keys ?? []),
                e.Value),
            StringComparer.Ordinal);

    /// <summary>The installed file's sections, with a key the new file spells another way for the same document under the new file's spelling.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, JsonElement>> Respelled(ParsedConfig installed, ParsedConfig incoming) =>
        installed.Sections.ToDictionary(
            s => s.Key,
            s => UpgradeKeys.Respell(s.Key, s.Value, incoming.Sections.GetValueOrDefault(s.Key)?.Keys ?? []),
            StringComparer.Ordinal);

    private const string DriftEffect = "every document there is treated as changed here";

    private const string TargetEffect = "an item there that needs a decision cannot say what replacing the tenant's document would do";

    /// <summary>
    /// A plan of one file's documents against the tenant, rolled back, for the given sections. In a section
    /// that deletes what its document leaves out, the tenant's own documents are handed back, as the
    /// effective document does, so the plan changes only keys the file names: it stages no delete of the
    /// tenant's own workflow (which a queued run refuses, marking the whole section) and no removal of a
    /// rule on a shared role (which a caller without the platform capability is refused).
    /// </summary>
    private async Task<UpgradeRead> ReadPlanAsync(
        IReadOnlyCollection<string> sections, IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> documents,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> held, string against, string effect, ConfigCaller caller, CancellationToken ct)
    {
        if (sections.Count == 0)
        {
            return new UpgradeRead(UpgradeDrift.None, ChangeIndex.Empty, []);
        }

        var body = sections.ToDictionary(
            s => s, s => UpgradeBody.WithOwn(s, documents[s], held.GetValueOrDefault(s) ?? new Dictionary<string, JsonElement>()), StringComparer.Ordinal);
        var run = await engine.RunAsync(UpgradeBody.Of(body), caller, apply: false, allowDestructive: false, ct);
        return UpgradeDrift.Read(sections, run.StatusCode, run.Response, against, effect);
    }

    /// <summary>
    /// Gives each item the words of the plan's own change for it. An item that needs a decision says what
    /// choosing the new file's version would do (the plan of the new file against the tenant), and what was
    /// changed here since install. An item the plan changes nothing for, in a section with no error, is not
    /// one: the tenant already holds what the file says in the engine's own terms, so it is left out and counted as kept.
    /// </summary>
    private static List<UpgradeItem> Describe(
        List<UpgradeItem> items, ConfigPlanResponse plan, ChangeIndex overwrite, ChangeIndex drift, string fromVersion)
    {
        var effective = new ChangeIndex(plan.Sections);
        var described = new List<UpgradeItem>();
        foreach (var item in items)
        {
            if (item.NeedsResolution)
            {
                Decide(item, overwrite.Find(item.Section, item.Key), drift.Find(item.Section, item.Key), fromVersion);
            }
            else if (effective.Find(item.Section, item.Key) is { } change)
            {
                item.Summary = change.Summary;
                item.Details = [.. change.Details];
            }
            else if (item.Outcome == UpgradeOutcomes.Changed && plan.Sections.FirstOrDefault(s => s.Section == item.Section) is { Errors.Count: 0, Conflicts.Count: 0 })
            {
                continue;
            }
            else
            {
                item.Summary = Sentence(item);
            }

            described.Add(item);
        }

        return described;
    }

    /// <summary>
    /// What each choice for an item that needs a decision would do, said only from what was read: removing a
    /// key the new file drops, replacing a key it changes or adds (the plan of the new file against the
    /// tenant), and once, that the tenant changed it since install. The details of the installed file's
    /// plan say what going back would do, which reads inverted here, so they are left out.
    /// </summary>
    private static void Decide(UpgradeItem item, ConfigChangeResponse? replace, ConfigChangeResponse? edit, string fromVersion)
    {
        item.Summary = Sentence(item);
        if (item.Change == UpgradeChanges.Removed)
        {
            item.Details = [$"Removing it deletes the tenant's document, with what was changed here since {fromVersion}."];
        }
        else if (replace is null)
        {
            item.Details = [$"What replacing it would do could not be read, because the new file could not be planned against this tenant's '{item.Section}' section."];
        }
        else
        {
            item.Summary = $"{item.Summary} Replacing it would {replace.Summary}.";
            item.Details = [.. replace.Details];
        }

        if (edit is not null)
        {
            item.Details = [.. item.Details, string.Equals(edit.Kind, "create", StringComparison.Ordinal)
                ? $"Changed here since {fromVersion}: this tenant no longer holds the copy {fromVersion} installed."
                : $"Changed here since {fromVersion}: this tenant's copy no longer matches what {fromVersion} installed."];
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

        notes.AddRange(AnomalyNotes(plan, items));
        return notes;
    }

    /// <summary>
    /// A change the plan holds for a key no item stands behind: something the tenant holds that a section
    /// could not hand back. Keys are matched under <see cref="UpgradeKeys.Canonical"/>, as the engine writes them.
    /// </summary>
    internal static List<string> AnomalyNotes(ConfigPlanResponse plan, IEnumerable<UpgradeItem> items)
    {
        var listed = items.Where(i => i.Outcome is UpgradeOutcomes.Created or UpgradeOutcomes.Changed or UpgradeOutcomes.Removed)
            .Select(i => (i.Section, Key: UpgradeKeys.Canonical(i.Section, i.Key))).ToHashSet();
        return [.. plan.Sections.SelectMany(s => s.Changes.Where(c => !listed.Contains((s.Section, UpgradeKeys.Canonical(s.Section, c.Key))))
            .Select(c => $"The plan also changes '{s.Section}/{c.Key}', which neither file names: {c.Summary}. It could not be kept as it is.")),];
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
    /// <summary>
    /// The documents of a section, and in a section that deletes what its document leaves out, the tenant's
    /// own documents the file does not name, handed back as they are. The file's version wins on a shared key.
    /// </summary>
    public static IReadOnlyDictionary<string, JsonElement> WithOwn(
        string section, IReadOnlyDictionary<string, JsonElement> documents, IReadOnlyDictionary<string, JsonElement> held)
    {
        if (!UpgradeClassifier.Converges(section))
        {
            return documents;
        }

        var merged = new Dictionary<string, JsonElement>(documents, StringComparer.Ordinal);
        foreach (var (key, document) in held)
        {
            merged.TryAdd(key, document);
        }

        return merged;
    }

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
