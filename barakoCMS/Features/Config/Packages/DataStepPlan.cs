using System.Text.Json;
using barakoCMS.Core;
using barakoCMS.Models;
using Marten;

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
    public static DataStepListing Listing(
        UpgradeTarget to, PackageManifest installed, ParsedConfig installedParsed, bool upgrade, ModuleDataStepKinds? kinds = null)
    {
        if (to.Manifest.DataSteps.Count == 0)
        {
            return DataStepListing.None;
        }

        // A downgrade runs nothing, but the file is held to what a first install holds it to.
        if (!upgrade)
        {
            return new DataStepListing([], DataStepRules.Check(to.Manifest.DataSteps, to.Parsed, null, kinds));
        }

        var held = installed.DataSteps.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var listed = to.Manifest.DataSteps.Where(s => !held.Contains(s.Id)).ToList();
        return new DataStepListing(listed, [.. DataStepRules.Check(listed, to.Parsed, null, kinds), .. DataStepRules.AgainstInstalled(listed, installedParsed, to.Parsed)]);
    }

    /// <summary>The 400 that refuses an install or a plan, or null when the listing has no error.</summary>
    public static string[]? Refusal(DataStepListing listing) => listing.Errors.Count > 0 ? [.. listing.Errors] : null;

    /// <summary>What stops an install of the counted steps whatever the tenant does next: more entries than one upgrade rewrites, a step that could not be counted, or one that cannot be done.</summary>
    public static List<string> Blockers(IEnumerable<UpgradeDataStep> counted) =>
        [.. DataStepRun.OverCap(counted) is { } over ? [over, .. DataStepRun.Refusals(counted)] : DataStepRun.Refusals(counted)];

    /// <summary>What a plan says of them.</summary>
    public static List<string> CapNotes(IEnumerable<UpgradeDataStep>? counted) =>
        counted is null ? [] : [.. Blockers(counted).Select(n => $"{n} An install of this plan is refused.")];

    /// <summary>
    /// The types of the listed steps that read values by the field's type (a convert and a step of a module's kind), as the
    /// tenant will hold them once the upgrade is applied: the file's own definition for a type of the effective document,
    /// the tenant's for any other. Null when no step needs one.
    /// </summary>
    public static async Task<Dictionary<string, ContentTypeDefinition>?> DefinitionsAsync(
        IDocumentSession session, IEnumerable<DataStep> listed, IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> effective, CancellationToken ct)
    {
        var types = listed.Where(s => s.Kind is not (DataStepKinds.RenameField or DataStepKinds.SetDefault or DataStepKinds.SplitField))
            .Select(s => ContentTypeName.Normalize(s.Type)).Distinct(StringComparer.Ordinal).ToList();
        if (types.Count == 0)
        {
            return null;
        }

        var written = effective.GetValueOrDefault("contentTypes") ?? new Dictionary<string, JsonElement>();
        var found = new Dictionary<string, ContentTypeDefinition>(StringComparer.Ordinal);
        foreach (var type in types)
        {
            var document = written.FirstOrDefault(d => ContentTypeName.Normalize(d.Key) == type);
            if (document.Key is not null && ConfigJson.Read<ContentTypeDefinition>(document.Key, document.Value, []) is { } file)
            {
                found[type] = file;
            }
            else if (await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(type, ct) is { } live)
            {
                found[type] = live;
            }
        }

        return found;
    }

    /// <summary>The errors of a file whose steps cannot be compared with an installed file: they are checked in full, as a first install checks them.</summary>
    public static List<string> ErrorsWithoutBaseline(PackageManifest manifest, ParsedConfig parsed, ModuleDataStepKinds? kinds = null) =>
        DataStepRules.Check(manifest.DataSteps, parsed, null, kinds);

    /// <summary>What a plan says when it has no installed file to compare the steps with.</summary>
    public static List<string> NotCompared(PackageManifest manifest) => manifest.DataSteps.Count == 0
        ? []
        : ["This file declares data steps. The installed file is not known, so which of them an upgrade would run is not worked out."];
}
