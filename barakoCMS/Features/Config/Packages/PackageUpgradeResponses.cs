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

    /// <summary>The data steps the new file holds and the installed one does not, in file order, with how many entries each would change. Left out when the new file declares none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UpgradeDataStep>? DataSteps { get; set; }
}

/// <summary>A data step an upgrade would run, and what it would do to this tenant's entries. An install that lists one runs it in the upgrade's own transaction.</summary>
internal sealed class UpgradeDataStep
{
    public string Id { get; set; } = string.Empty;

    /// <summary><c>renameField</c>, <c>setDefault</c>, <c>splitField</c>, <c>convert</c>, or a kind a module adds, written as <c>Module.kind</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    /// <summary>The field a rename takes values from.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? From { get; set; }

    /// <summary>The field a rename moves values to.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? To { get; set; }

    /// <summary>The field a default is set on, a split reads, or a convert converts.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; set; }

    /// <summary>The two fields a split writes, first then second, or the fields a step of a module's kind may write.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Fields { get; set; }

    /// <summary>How many entries the step would change.</summary>
    public int Entries { get; set; }

    /// <summary>
    /// For a rename, how many of those already hold a value under the new name, which stays, and the old value is dropped.
    /// For a split, how many of those already hold a value in one of the two fields, which keeps it. For a convert, how many
    /// entries hold a value that does not become a value of the new type, and an install is refused while there is one.
    /// Always 0 for a default and for a step of a module's kind.
    /// </summary>
    public int Skipped { get; set; }

    /// <summary>How many entries the type holds.</summary>
    public int Total { get; set; }

    public string Summary { get; set; } = string.Empty;

    /// <summary>Why an install of this step is refused whatever the entries hold now: a module's code failed, the step reads too many entries, or a value cannot be converted. Not part of the answer.</summary>
    [JsonIgnore]
    public string? Refusal { get; set; }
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
