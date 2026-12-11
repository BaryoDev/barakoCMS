using System.Text.Json.Serialization;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// What a plan of another version of the installed package adds to its answer: how the file differs
/// from the one the tenant runs, and what the tenant changed since it was installed.
/// </summary>
internal sealed class UpgradeBlock
{
    public string FromVersion { get; set; } = string.Empty;

    /// <summary>The hash the tenant's record holds, which is the hash of the file it runs.</summary>
    public string FromHash { get; set; } = string.Empty;

    public string ToVersion { get; set; } = string.Empty;

    /// <summary><c>upgrade</c> or <c>downgrade</c>, by semver precedence of the two versions.</summary>
    public string Direction { get; set; } = UpgradeDirections.Upgrade;

    /// <summary>Where the installed file came from: <c>recorded</c>, <c>supplied</c> or <c>missing</c>.</summary>
    public string Baseline { get; set; } = UpgradeBaselines.Missing;

    /// <summary>
    /// A digest of the plan's changes, the items and both hashes, for the install that will take it
    /// back. Absent when the baseline is missing, since there is nothing to bind.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; set; }

    /// <summary>Only the keys that change something or need a decision, never more than the two files hold.</summary>
    public List<UpgradeItem> Items { get; set; } = [];

    /// <summary>Per section, how many documents the tenant holds that no item lists.</summary>
    public SortedDictionary<string, int> Kept { get; set; } = new(StringComparer.Ordinal);

    public List<string> Notes { get; set; } = [];
}

/// <summary>One key of one section: how the new file differs from the installed one, and what that does here.</summary>
internal sealed class UpgradeItem
{
    public string Section { get; set; } = string.Empty;

    public string Key { get; set; } = string.Empty;

    /// <summary>How the new file differs from the installed one for this key: <c>added</c>, <c>changed</c> or <c>removed</c>. A key it does not differ for is not listed.</summary>
    public string Change { get; set; } = string.Empty;

    /// <summary>The tenant's document is not what the installed file made, or the tenant removed it.</summary>
    public bool ChangedSinceInstall { get; set; }

    /// <summary><c>created</c>, <c>changed</c>, <c>removed</c>, <c>orphaned</c> or <c>needs-resolution</c>.</summary>
    public string Outcome { get; set; } = string.Empty;

    public bool NeedsResolution { get; set; }

    /// <summary>
    /// What the request chose for an item that needs a decision: <c>keep</c>, <c>overwrite</c> or
    /// <c>remove</c>. Absent when the request chose nothing for it, and for an item that needs no decision.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Resolution { get; set; }

    public string Summary { get; set; } = string.Empty;

    public List<string> Details { get; set; } = [];
}

internal static class UpgradeDirections
{
    public const string Upgrade = "upgrade";

    public const string Downgrade = "downgrade";
}

internal static class UpgradeBaselines
{
    public const string Recorded = "recorded";

    public const string Supplied = "supplied";

    public const string Missing = "missing";
}

internal static class UpgradeChanges
{
    public const string Added = "added";

    public const string Changed = "changed";

    public const string Removed = "removed";
}

internal static class UpgradeOutcomes
{
    public const string Created = "created";

    public const string Changed = "changed";

    public const string Removed = "removed";

    public const string Orphaned = "orphaned";

    public const string NeedsResolution = "needs-resolution";
}
