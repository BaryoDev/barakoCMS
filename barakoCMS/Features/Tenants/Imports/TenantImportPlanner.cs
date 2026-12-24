using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports.Check;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>The sentences a plan refuses with. Fixed text: a refusal never carries a line of the file or an exception message.</summary>
internal static class TenantImportSentences
{
    public const string Malformed = "The manifest does not have the shape an export writes.";
    public const string NotAnExport = "The file is not a tenant export archive.";
    public const string FormatNewer = "The archive format is newer than this host reads.";
    public const string FormatInvalid = "The archive format version is not valid.";
    public const string VersionUnreadable = "The core version of the archive or of this host cannot be read.";
    public const string OtherMajor = "The archive was written by another major version of the core.";
    public const string CoreNewer = "The archive was written by a newer version of the core than this host.";
    public const string NoHandle = "The archive names no valid tenant handle.";
    public const string OtherHandle = "The archive is of another handle than the one in the route.";
    public const string PartitionMismatch = "The partition id of the archive is not the one its handle gives.";
    public const string BadEntryRecord = "The manifest lists an entry name this import does not accept, or lists one twice.";
    public const string BadEntryNumbers = "The manifest lists an entry with a size or a hash that is not valid.";
    public const string OverCap = "The declared size of the archive is over what this host exports and imports.";
    public const string ExtraInZip = "The zip holds an entry the manifest does not list.";
    public const string SizeDiffers = "The size of an entry in the zip is not the size the manifest states.";
    public const string MissingFromZip = "The manifest lists an entry the zip does not hold.";
    public const string UnnamedEntry = "The zip holds an entry that no source names.";
    public const string TooManySources = "The manifest lists more sources than this host reads.";
    public const string SourceTwice = "The manifest lists a source twice.";
    public const string UnknownSource = "The archive holds a source this host does not map, which belongs to a module this host does not run.";
    public const string BadPart = "A part of a source is not at the path its source name gives, or its numbers are not valid.";
    public const string PartNotListed = "A part of a source is not among the manifest's entries, or differs from its entry.";
    public const string RowsDiffer = "The rows of a source are not the sum of the rows of its parts.";
    public const string RowsTooLarge = "A source states more rows than this host reads.";
    public const string ModeDiffers = "The archive writes a source as another kind than this host stores it:";
    public const string TooManyMembers = "The archive holds more member rows than this host imports in one job (100,000).";
}

/// <summary>The refusals of a plan: distinct fixed sentences, at most 50.</summary>
internal sealed class TenantImportRefusals
{
    private readonly List<string> _items = [];
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Items => _items;

    public bool Any => _items.Count > 0;

    public void Add(string sentence)
    {
        if (_items.Count < TenantImportLimits.MaxRefusals && _seen.Add(sentence))
        {
            _items.Add(sentence);
        }
    }
}

/// <summary>What the plan needs to know about this host.</summary>
/// <param name="Handle">The handle in the route.</param>
/// <param name="Version">This host's core version.</param>
/// <param name="State">The state of the handle.</param>
/// <param name="Inventory">Where this host's data lives and what its export and import do with each.</param>
/// <param name="MaxBytes">The export's cap on an archive, which an archive an import reads is held to as well.</param>
/// <param name="ImportMembers">Whether the request asks for the members of the archive. Off, the members are listed and skipped.</param>
/// <param name="ImportFiles">Whether this host's file store imports files. Off, the files are listed and skipped with that reason.</param>
internal sealed record TenantImportHost(
    string Handle, string Version, TenantImportHandleState State, TenantDocumentInventory Inventory, long MaxBytes, bool ImportMembers = false,
    bool ImportFiles = false);

/// <summary>
/// Builds the plan from the manifest, the zip directory, this host's inventory and import decisions, and the state
/// of the handle. This host decides: a type name in the file is compared with this host's own source names and is
/// never resolved, and a mode the file claims is checked against the one this host declares.
/// </summary>
internal static class TenantImportPlanner
{
    public static Response Unreadable(IReadOnlyList<string> sentences, TenantImportHandleState state, string hostVersion) => new()
    {
        HostCoreVersion = Clean(hostVersion),
        Handle = new PlanHandle { MatchesPath = false, State = state.ToString() },
        Refusals = [.. sentences.Take(TenantImportLimits.MaxRefusals)],
        CanImport = false,
    };

    public static Response Build(TenantImportManifest m, IReadOnlyDictionary<string, long> zip, TenantImportHost host)
    {
        var refusals = new TenantImportRefusals();
        var matches = m.TenantHandle == host.Handle;
        var response = new Response
        {
            Format = Clean(m.Format),
            FormatVersion = (int)Math.Clamp(m.FormatVersion ?? 0, 0, int.MaxValue),
            ArchiveCoreVersion = Clean(m.CoreVersion),
            HostCoreVersion = Clean(host.Version),
            Tenant = new PlanTenant { Handle = Clean(m.TenantHandle), Name = Clean(m.TenantName), Status = Clean(m.TenantStatus) },
            Consistent = m.Consistent,
            IncludesAudit = m.IncludesAudit,
            Handle = new PlanHandle { MatchesPath = matches, State = host.State.ToString() },
            Files = new PlanFiles { Count = m.FilesCount, Bytes = m.FilesBytes, Missing = m.FilesMissing },
        };

        if (m.Malformed)
        {
            refusals.Add(TenantImportSentences.Malformed);
        }

        CheckHeader(m, host, matches, refusals);
        TenantImportManifestChecks.CheckEntryRecords(m, host.MaxBytes, refusals);
        TenantImportManifestChecks.CompareWithDirectory(m, zip, refusals);
        PlanSources(m, host, response, refusals);
        CheckEveryEntryIsNamed(m, refusals);

        response.Refusals = [.. refusals.Items];
        response.CanImport = !refusals.Any && matches && host.State is TenantImportHandleState.Free or TenantImportHandleState.Erased;
        return response;
    }

    private static void CheckHeader(TenantImportManifest m, TenantImportHost host, bool matchesPath, TenantImportRefusals refusals)
    {
        if (m.Format != TenantExportArchive.Format)
        {
            refusals.Add(TenantImportSentences.NotAnExport);
        }

        if (m.FormatVersion is null or < 1)
        {
            refusals.Add(TenantImportSentences.FormatInvalid);
        }
        else if (m.FormatVersion > TenantExportArchive.FormatVersion)
        {
            refusals.Add(TenantImportSentences.FormatNewer);
        }

        CheckCoreVersion(m.CoreVersion, host.Version, refusals);
        if (!TenantHandles.IsValidHandle(m.TenantHandle))
        {
            refusals.Add(TenantImportSentences.NoHandle);
        }
        else
        {
            if (!matchesPath)
            {
                refusals.Add(TenantImportSentences.OtherHandle);
            }

            if (m.PartitionId != TenantScopes.TenantIdFor(m.TenantHandle!))
            {
                refusals.Add(TenantImportSentences.PartitionMismatch);
            }
        }
    }

    private static readonly Regex MajorMinor = new(@"\A([0-9]{1,6})\.([0-9]{1,6})(?:[.+-]|\z)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static void CheckCoreVersion(string? archiveVersion, string hostVersion, TenantImportRefusals refusals)
    {
        var archive = MajorMinor.Match(archiveVersion ?? string.Empty);
        var host = MajorMinor.Match(hostVersion);
        if (!archive.Success || !host.Success)
        {
            refusals.Add(TenantImportSentences.VersionUnreadable);
            return;
        }

        var (archiveMajor, archiveMinor) = (int.Parse(archive.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(archive.Groups[2].Value, CultureInfo.InvariantCulture));
        var (hostMajor, hostMinor) = (int.Parse(host.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(host.Groups[2].Value, CultureInfo.InvariantCulture));
        if (archiveMajor != hostMajor)
        {
            refusals.Add(TenantImportSentences.OtherMajor);
        }
        else if (archiveMinor > hostMinor)
        {
            refusals.Add(TenantImportSentences.CoreNewer);
        }
    }

    private static void PlanSources(TenantImportManifest m, TenantImportHost host, Response response, TenantImportRefusals refusals)
    {
        if (m.Sources.Count > TenantImportLimits.MaxSources || m.NotExportedSources.Count > TenantImportLimits.MaxSources)
        {
            refusals.Add(TenantImportSentences.TooManySources);
            return;
        }

        var known = new Dictionary<string, TenantRowSource>(StringComparer.Ordinal);
        foreach (var source in host.Inventory.Sources)
        {
            known.TryAdd(source.Name, source);
        }

        var entries = new Dictionary<string, TenantImportManifest.Entry>(StringComparer.Ordinal);
        foreach (var entry in m.Entries.Where(e => e.Path is not null))
        {
            entries.TryAdd(entry.Path!, entry);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in m.Sources.Where(s => s.Name is not null))
        {
            if (!seen.Add(source.Name!))
            {
                refusals.Add(TenantImportSentences.SourceTwice);
            }
            else if (!known.TryGetValue(source.Name!, out var hostSource)
                     || !string.Equals(source.DocumentType, hostSource.DocumentType?.FullName, StringComparison.Ordinal))
            {
                response.UnknownSources.Add(Clean(source.Name));
                refusals.Add(TenantImportSentences.UnknownSource);
            }
            else
            {
                PlanSource(source, hostSource, host, entries, response, refusals);
            }
        }

        foreach (var left in m.NotExportedSources.Where(s => s.Source is not null))
        {
            var reason = known.TryGetValue(left.Source!, out var own) && host.Inventory.ExportPolicyOf(own) is { } policy
                ? policy.NotWrittenReason
                : Clean(left.Reason);
            response.WillSkip.Add(new PlanSkip { Source = Clean(left.Source), Rows = ShownRows(left.Rows, refusals), Reason = reason });
        }
    }

    private static void PlanSource(
        TenantImportManifest.Source source, TenantRowSource hostSource, TenantImportHost host,
        Dictionary<string, TenantImportManifest.Entry> entries, Response response, TenantImportRefusals refusals)
    {
        var rows = ShownRows(source.Rows, refusals);
        var export = host.Inventory.ExportPolicyOf(hostSource);
        var decision = CoreTenantImportPolicies.Decide(hostSource, export, host.ImportMembers, host.ImportFiles);
        CheckParts(source, hostSource, entries, refusals);
        if (hostSource.DocumentType == typeof(Membership))
        {
            response.Members = new PlanMembers { Rows = rows, Imported = decision.WritesRows };
            if (decision.WritesRows && rows > TenantImportLimits.MaxMemberRows)
            {
                refusals.Add(TenantImportSentences.TooManyMembers);
            }
        }

        // The kind the file writes the source as has to be the kind this host declares, also for a source this host skips.
        if (export is { Mode: not TenantExportMode.Exclude } && !string.Equals(source.Mode, export.Mode.ToString(), StringComparison.Ordinal))
        {
            refusals.Add($"{TenantImportSentences.ModeDiffers} {hostSource.Name}.");
            return;
        }

        if (!decision.WritesRows)
        {
            response.WillSkip.Add(new PlanSkip { Source = hostSource.Name, Rows = rows, Reason = decision.Note! });
            return;
        }

        response.WillImport.Add(new PlanSource { Source = hostSource.Name, Rows = rows });
    }

    /// <summary>A row count as the plan shows it: never negative, and never more than this host reads, so no sum of counts overflows.</summary>
    private static long ShownRows(long? stated, TenantImportRefusals refusals)
    {
        if (stated > TenantImportLimits.MaxRows)
        {
            refusals.Add(TenantImportSentences.RowsTooLarge);
            return TenantImportLimits.MaxRows;
        }

        return Math.Max(0, stated ?? 0);
    }

    /// <summary>The parts are at the paths the source's name gives, in order, with valid numbers, listed among the entries, and their rows add up.</summary>
    private static void CheckParts(
        TenantImportManifest.Source source, TenantRowSource hostSource,
        Dictionary<string, TenantImportManifest.Entry> entries, TenantImportRefusals refusals)
    {
        var members = hostSource.DocumentType == typeof(Membership);
        Int128 sum = 0;
        for (var i = 0; i < source.Parts.Count; i++)
        {
            var part = source.Parts[i];
            var expected = members && i == 0
                ? TenantExportPaths.MembersEntry
                : $"data/{TenantExportPaths.SourceFolder(hostSource.Name)}/part-{i + 1:D4}.ndjson";
            if ((members && i > 0) || part.Path != expected || part.Rows is null or < 0 || part.Bytes is null or < 0 || !TenantImportManifestChecks.IsSha256(part.Sha256))
            {
                refusals.Add(TenantImportSentences.BadPart);
                continue;
            }

            sum += part.Rows.Value;
            if (!entries.TryGetValue(expected, out var entry) || entry.Bytes != part.Bytes || entry.Sha256 != part.Sha256)
            {
                refusals.Add(TenantImportSentences.PartNotListed);
            }
        }

        if (source.Rows is null or < 0 || sum != source.Rows)
        {
            refusals.Add(TenantImportSentences.RowsDiffer);
        }
    }

    /// <summary>Every entry that is not a file's bytes is named by a part of a source.</summary>
    private static void CheckEveryEntryIsNamed(TenantImportManifest m, TenantImportRefusals refusals)
    {
        var named = m.Sources.SelectMany(s => s.Parts).Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
        if (m.Entries.Any(e => e.Path is not null && !e.Path.StartsWith("files/", StringComparison.Ordinal) && !named.Contains(e.Path)))
        {
            refusals.Add(TenantImportSentences.UnnamedEntry);
        }
    }

    /// <summary>A text from the archive as it may be shown: control, format and separator characters removed, cut to 200 characters.</summary>
    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var text = new StringBuilder(Math.Min(value.Length, TenantImportLimits.MaxText + 1));
        foreach (var c in value)
        {
            if (IsHidden(c))
            {
                continue;
            }

            text.Append(c);
            if (text.Length >= TenantImportLimits.MaxText)
            {
                break;
            }
        }

        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            text.Length--;
        }

        return text.ToString();
    }

    /// <summary>True for a character <see cref="Clean"/> removes: control, format, separator, unassigned and private use.</summary>
    public static bool IsHidden(char c) =>
        char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse;
}
