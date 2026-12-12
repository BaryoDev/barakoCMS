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
    public const string NotRunYet =
        "The server does not run data steps yet, so an upgrade that lists one is refused. Nothing was applied.";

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

    /// <summary>The status and the errors that refuse an install, or null when it lists no step and the listing has no error.</summary>
    public static (int Status, string[] Errors)? Refusal(DataStepListing listing)
    {
        if (listing.Errors.Count > 0)
        {
            return (400, [.. listing.Errors]);
        }

        if (listing.Listed.Count == 0)
        {
            return null;
        }

        var ids = string.Join(", ", listing.Listed.Take(20).Select(s => s.Id));
        var more = listing.Listed.Count > 20 ? ", ..." : string.Empty;
        return (409, [$"This version lists {listing.Listed.Count} data step(s) the installed version does not hold: {ids}{more}. {NotRunYet}"]);
    }

    /// <summary>The errors of a file whose steps cannot be compared with an installed file: they are checked in full, as a first install checks them.</summary>
    public static List<string> ErrorsWithoutBaseline(PackageManifest manifest, ParsedConfig parsed) =>
        DataStepRules.Check(manifest.DataSteps, parsed);

    /// <summary>What a plan says when it has no installed file to compare the steps with.</summary>
    public static List<string> NotCompared(PackageManifest manifest) => manifest.DataSteps.Count == 0
        ? []
        : ["This file declares data steps. The installed file is not known, so which of them an upgrade would run is not worked out."];
}
