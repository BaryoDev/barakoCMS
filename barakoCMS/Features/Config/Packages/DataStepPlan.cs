namespace barakoCMS.Features.Config.Packages;

/// <summary>The data steps an upgrade lists, and what stops the plan or the install of them.</summary>
internal sealed record DataStepListing(List<DataStep> Listed, List<string> Errors)
{
    public static DataStepListing None { get; } = new([], []);
}

/// <summary>
/// Which data steps an upgrade would run: those the new file holds whose id the installed file does not.
/// The installed file is the record of what already ran, so a tenant that skips a version still gets
/// every step, and a step both files hold is not listed. A downgrade lists none. Only the steps it lists
/// are checked against the file's types: a step the installed file holds already ran, and a later step
/// may have renamed the field it names.
/// </summary>
internal static class DataStepPlan
{
    public static DataStepListing Listing(UpgradeTarget to, PackageManifest installed, ParsedConfig installedParsed, bool upgrade)
    {
        if (to.Manifest.DataSteps.Count == 0)
        {
            return DataStepListing.None;
        }

        // A downgrade runs nothing, but the file is held to what a first install holds it to.
        if (!upgrade)
        {
            return new DataStepListing([], DataStepRules.Check(to.Manifest.DataSteps, to.Parsed));
        }

        var held = installed.DataSteps.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var listed = to.Manifest.DataSteps.Where(s => !held.Contains(s.Id)).ToList();
        return new DataStepListing(listed, [.. DataStepRules.Check(listed, to.Parsed), .. DataStepRules.AgainstInstalled(listed, installedParsed, to.Parsed)]);
    }

    /// <summary>The 400 that refuses an install or a plan, or null when the listing has no error.</summary>
    public static string[]? Refusal(DataStepListing listing) => listing.Errors.Count > 0 ? [.. listing.Errors] : null;

    /// <summary>What a plan says when the listed steps rewrite more entries than one upgrade may.</summary>
    public static List<string> CapNotes(IEnumerable<UpgradeDataStep>? counted) =>
        counted is not null && DataStepRun.OverCap(counted) is { } over ? [$"{over} An install of this plan is refused."] : [];

    /// <summary>The errors of a file whose steps cannot be compared with an installed file: they are checked in full, as a first install checks them.</summary>
    public static List<string> ErrorsWithoutBaseline(PackageManifest manifest, ParsedConfig parsed) =>
        DataStepRules.Check(manifest.DataSteps, parsed);

    /// <summary>What a plan says when it has no installed file to compare the steps with.</summary>
    public static List<string> NotCompared(PackageManifest manifest) => manifest.DataSteps.Count == 0
        ? []
        : ["This file declares data steps. The installed file is not known, so which of them an upgrade would run is not worked out."];
}
