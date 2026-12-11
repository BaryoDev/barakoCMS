using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What the tenant changed since the installed file was applied, as a plan of that file says.</summary>
/// <param name="Changed">Per section, the keys of the installed file that a plan of it would change here.</param>
/// <param name="Untrusted">Sections where that plan could not be read, so every key counts as changed.</param>
internal sealed record UpgradeDrift(
    IReadOnlyDictionary<string, IReadOnlySet<string>> Changed, IReadOnlySet<string> Untrusted)
{
    public static UpgradeDrift None { get; } = new(new Dictionary<string, IReadOnlySet<string>>(), new HashSet<string>());

    public bool IsChanged(string section, string key) =>
        Untrusted.Contains(section) || (Changed.TryGetValue(section, out var keys) && keys.Contains(key));
}

/// <summary>One section of the effective document, the items it needs, and how many documents it leaves be.</summary>
internal sealed record ClassifiedSection(
    Dictionary<string, JsonElement> Effective, List<UpgradeItem> Items, int Kept);

/// <summary>
/// Sorts each key of a section into what an upgrade does with it, from the installed file (A), the new
/// file (B) and what the tenant holds now, and builds the document the engine is asked to plan.
/// </summary>
/// <remarks>
/// <para>
/// The engine converges a tenant to "exactly the file" for workflows, connectors, permission rules
/// and test cases, and only adds and changes for the rest. An upgrade must converge to B only where B
/// differs from A. So in a converging section every document the package does not change is handed
/// to the engine as the tenant holds it, and the engine sees nothing to do. Where a decision is
/// needed the tenant's own version is kept, never overwritten: the plan does not choose for the admin.
/// </para>
/// <para>
/// Bound: a section of a file holds at most <see cref="ConfigDocument.MaxDocumentsPerSection"/>
/// documents, and items are made only for keys one of the two files names, so a list built here is
/// bounded by the files and not by what the tenant holds.
/// </para>
/// </remarks>
internal static class UpgradeClassifier
{
    /// <summary>
    /// Sections whose engine rule is "add and change, never remove". Any other section, including one a
    /// module adds, is treated as converging: handing the engine a document it already matches is
    /// harmless, and leaving one out of a section that deletes what is missing is not.
    /// </summary>
    private static readonly HashSet<string> NonConverging = new(StringComparer.Ordinal)
    {
        "contentTypes", "roles", "numbering", "siteSettings",
    };

    public static bool Converges(string section) => !NonConverging.Contains(section);

    public static ClassifiedSection Classify(
        string section,
        IReadOnlyDictionary<string, JsonElement> installed,
        IReadOnlyDictionary<string, JsonElement> incoming,
        IReadOnlyDictionary<string, JsonElement> held,
        UpgradeDrift drift)
    {
        var converges = Converges(section);
        var effective = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var items = new List<UpgradeItem>();

        foreach (var key in installed.Keys.Union(incoming.Keys).Order(StringComparer.Ordinal))
        {
            var facts = new KeyFacts(
                section, key, converges,
                installed.TryGetValue(key, out var a) ? a : null,
                incoming.TryGetValue(key, out var b) ? b : null,
                held.TryGetValue(key, out var current) ? current : null,
                drift);

            if (facts.InIncoming && !facts.InInstalled)
            {
                Added(facts, effective, items);
            }
            else if (facts.InIncoming)
            {
                Both(facts, effective, items);
            }
            else
            {
                Removed(facts, effective, items);
            }
        }

        if (converges)
        {
            // A document the tenant made and neither file names stays as it is.
            foreach (var (key, document) in held.Where(h => !installed.ContainsKey(h.Key) && !incoming.ContainsKey(h.Key)))
            {
                effective[key] = document;
            }
        }

        var listed = items.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        return new ClassifiedSection(effective, items, held.Keys.Count(k => !listed.Contains(k)));
    }

    /// <summary>In B and not in A.</summary>
    private static void Added(KeyFacts k, Dictionary<string, JsonElement> effective, List<UpgradeItem> items)
    {
        if (k.Current is null)
        {
            effective[k.Key] = k.Incoming!.Value;
            items.Add(Item(k, UpgradeChanges.Added, UpgradeOutcomes.Created, changedSinceInstall: false));
        }
        else if (k.HeldAsIncoming)
        {
            effective[k.Key] = k.Incoming!.Value;
        }
        else
        {
            // The tenant holds a key the package now adds, so applying it would change that, not create it.
            Keep(k, effective);
            items.Add(Item(k, UpgradeChanges.Added, UpgradeOutcomes.NeedsResolution, changedSinceInstall: true));
        }
    }

    /// <summary>In A and in B.</summary>
    private static void Both(KeyFacts k, Dictionary<string, JsonElement> effective, List<UpgradeItem> items)
    {
        if (k.SameInBoth)
        {
            // The package does not change it. A converging section is handed the tenant's own, so the engine sees no change.
            Keep(k, effective);
        }
        else if (!k.Edited)
        {
            effective[k.Key] = k.Incoming!.Value;
            items.Add(Item(k, UpgradeChanges.Changed, UpgradeOutcomes.Changed, changedSinceInstall: false));
        }
        else if (k.HeldAsIncoming)
        {
            effective[k.Key] = k.Incoming!.Value;
        }
        else
        {
            Keep(k, effective);
            items.Add(Item(k, UpgradeChanges.Changed, UpgradeOutcomes.NeedsResolution, changedSinceInstall: true));
        }
    }

    /// <summary>In A and not in B.</summary>
    private static void Removed(KeyFacts k, Dictionary<string, JsonElement> effective, List<UpgradeItem> items)
    {
        if (k.Current is null)
        {
            // The tenant removed it already, so there is nothing to remove and nothing to decide.
            return;
        }

        if (!k.Converges)
        {
            // The engine never removes one of these, so no choice changes anything: it stays, as the package's no more.
            items.Add(Item(k, UpgradeChanges.Removed, UpgradeOutcomes.Orphaned, changedSinceInstall: k.Edited));
        }
        else if (!k.Edited)
        {
            // Left out of the effective document, so the engine plans its removal, which needs consent.
            items.Add(Item(k, UpgradeChanges.Removed, UpgradeOutcomes.Removed, changedSinceInstall: false));
        }
        else
        {
            Keep(k, effective);
            items.Add(Item(k, UpgradeChanges.Removed, UpgradeOutcomes.NeedsResolution, changedSinceInstall: true));
        }
    }

    /// <summary>The tenant's own document, where the section would otherwise delete what the document leaves out.</summary>
    private static void Keep(KeyFacts k, Dictionary<string, JsonElement> effective)
    {
        if (k.Converges && k.Current is { } current)
        {
            effective[k.Key] = current;
        }
    }

    private static UpgradeItem Item(KeyFacts k, string change, string outcome, bool changedSinceInstall) => new()
    {
        Section = k.Section,
        Key = k.Key,
        Change = change,
        ChangedSinceInstall = changedSinceInstall,
        Outcome = outcome,
        NeedsResolution = outcome == UpgradeOutcomes.NeedsResolution,
    };

    /// <summary>What is known about one key, and the questions the rules ask of it.</summary>
    private sealed record KeyFacts(
        string Section, string Key, bool Converges, JsonElement? Installed, JsonElement? Incoming, JsonElement? Current, UpgradeDrift Drift)
    {
        public bool InInstalled => Installed is not null;

        public bool InIncoming => Incoming is not null;

        public bool SameInBoth => Same(Installed!.Value, Incoming!.Value);

        public bool HeldAsIncoming => Current is { } current && Same(current, Incoming!.Value);

        /// <summary>
        /// The tenant's document is not what the installed file made: a plan of that file would change it,
        /// or the tenant no longer holds it.
        /// </summary>
        public bool Edited => Current is null || Drift.IsChanged(Section, Key);
    }

    private static bool Same(JsonElement left, JsonElement right) =>
        PackageHash.TryCanonical(left, out var a) && PackageHash.TryCanonical(right, out var b) && a == b;
}
