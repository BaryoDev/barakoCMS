using System.Text.Json;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What an install of another version of the installed package is told: the plan it covers, and what to do with each item that needs a decision.</summary>
internal sealed class UpgradeOptions
{
    /// <summary>The <c>token</c> a plan returned, for the same file and the same <see cref="Resolutions"/>.</summary>
    public string? ExpectPlan { get; set; }

    /// <summary>Allows the destructive changes of the plan <see cref="ExpectPlan"/> names, and no others.</summary>
    public bool AllowDestructive { get; set; }

    /// <summary>
    /// A choice for each item that needs one, by <c>section/key</c>: <c>keep</c> the tenant's version,
    /// <c>overwrite</c> it with the new file's, or <c>remove</c> what the new file no longer has.
    /// </summary>
    public Dictionary<string, string>? Resolutions { get; set; }

    /// <summary>The file of the installed version, for a record that keeps no file. Its hash has to be the record's.</summary>
    public JsonElement From { get; set; }
}

/// <summary>The values a resolution takes, and the rules a request's resolutions have to meet before any item is looked at.</summary>
internal static class ResolutionRules
{
    public const string Keep = "keep";

    public const string Overwrite = "overwrite";

    public const string Remove = "remove";

    /// <summary>The most resolutions a request holds.</summary>
    public const int Max = 1000;

    public static bool IsValue(string? value) => value is Keep or Overwrite or Remove;

    /// <summary>A key is <c>section/key</c>, both halves not empty.</summary>
    public static bool IsKey(string? name)
    {
        var at = name?.IndexOf('/') ?? -1;
        return at > 0 && at < name!.Length - 1;
    }

    /// <summary>Why a request's resolutions cannot be read, or null. Checked before any item is looked at.</summary>
    public static string? Problem(IReadOnlyDictionary<string, string>? resolutions) =>
        resolutions is null ? null
        : resolutions.Count > Max ? $"resolutions holds at most {Max} entries."
        : !resolutions.Keys.All(IsKey) ? "Every key of resolutions is section/key, for example contentTypes/post."
        : !resolutions.Values.All(IsValue) ? $"Every value of resolutions is {Keep}, {Overwrite} or {Remove}."
        : null;
}

/// <summary>
/// Gives each resolution to the item it names, and puts it into the effective document: what the
/// engine is then asked to plan or apply.
/// </summary>
internal static class UpgradeResolutions
{
    private const int MaxErrors = 20;

    /// <summary>
    /// Sets <see cref="UpgradeItem.Resolution"/> on the items the resolutions name and changes the effective
    /// documents to match. A key that names no item that needs a decision, a value the item does not take,
    /// and two keys for one item are errors, so nothing the request says is left unread. Keys are matched
    /// under <see cref="UpgradeKeys.Canonical"/>, in .NET, as every other key of an upgrade is.
    /// </summary>
    public static List<string> Apply(
        IReadOnlyDictionary<string, string>? resolutions,
        IReadOnlyDictionary<string, ClassifiedSection> sections,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> incoming)
    {
        var errors = new List<string>();
        if (resolutions is null or { Count: 0 })
        {
            return errors;
        }

        var open = sections.SelectMany(s => s.Value.Items.Where(i => i.NeedsResolution).Select(i => (Section: s.Key, Item: i)))
            .GroupBy(x => (x.Section, Key: UpgradeKeys.Canonical(x.Section, x.Item.Key)))
            .ToDictionary(g => g.Key, g => g.First().Item);
        foreach (var (name, value) in resolutions.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            var at = name.IndexOf('/');
            var section = at > 0 ? name[..at] : string.Empty;
            if (!open.TryGetValue((section, UpgradeKeys.Canonical(section, name[(at + 1)..])), out var item))
            {
                errors.Add($"resolutions names '{Clip(name)}', which is not an item that needs a decision. Plan the file to see which are.");
            }
            else if (!Allowed(item, value))
            {
                errors.Add($"resolutions gives '{Clip(name)}' the value '{Clip(value)}', and for this item it is {string.Join(" or ", Values(item))}.");
            }
            else if (item.Resolution is not null)
            {
                errors.Add($"resolutions names '{Clip(name)}' twice, under two spellings of one key.");
            }
            else
            {
                item.Resolution = value;
                Put(item, value, sections[section].Effective, incoming.GetValueOrDefault(section));
            }
        }

        return Bounded(errors);
    }

    /// <summary>The items that need a decision and have none.</summary>
    public static List<UpgradeItem> Open(IEnumerable<UpgradeItem> items) =>
        [.. items.Where(i => i.NeedsResolution && i.Resolution is null)];

    /// <summary>The values an item takes: a key the new file drops is kept or removed, any other is kept or overwritten.</summary>
    private static string[] Values(UpgradeItem item) =>
        item.Change == UpgradeChanges.Removed ? [ResolutionRules.Keep, ResolutionRules.Remove] : [ResolutionRules.Keep, ResolutionRules.Overwrite];

    private static bool Allowed(UpgradeItem item, string value) => Values(item).Contains(value);

    /// <summary>
    /// The classifier left the tenant's own document for the item. Overwrite swaps in the new file's, and
    /// remove leaves the key out, which a section that deletes what its document leaves out then plans as a removal.
    /// </summary>
    private static void Put(UpgradeItem item, string value, Dictionary<string, JsonElement> effective, IReadOnlyDictionary<string, JsonElement>? incoming)
    {
        if (value == ResolutionRules.Overwrite && incoming is not null && incoming.TryGetValue(item.Key, out var document))
        {
            effective[item.Key] = document;
        }
        else if (value == ResolutionRules.Remove)
        {
            effective.Remove(item.Key);
        }
    }

    private static string Clip(string text) => text.Length <= 80 ? text : text[..80] + "...";

    private static List<string> Bounded(List<string> errors) => errors.Count <= MaxErrors
        ? errors
        : [.. errors.Take(MaxErrors), $"{errors.Count - MaxErrors} more problems with resolutions are not listed."];
}
