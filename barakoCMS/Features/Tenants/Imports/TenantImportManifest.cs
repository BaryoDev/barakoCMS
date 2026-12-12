using System.Text.Json;
using System.Text.RegularExpressions;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The manifest of an export archive as a plain object, read without throwing. A value of the wrong type is left
/// null and sets <see cref="Malformed"/>, so a file cannot make the reader fail by being the wrong shape.
/// </summary>
internal sealed class TenantImportManifest
{
    internal sealed record Part(string? Path, long? Rows, long? Bytes, string? Sha256);

    internal sealed record Source(string? Name, string? DocumentType, string? Mode, long? Rows, IReadOnlyList<Part> Parts);

    internal sealed record NotExported(string? Source, long? Rows, string? Reason);

    internal sealed record Entry(string? Path, long? Bytes, string? Sha256);

    public string? Format { get; private set; }
    public long? FormatVersion { get; private set; }
    public string? CoreVersion { get; private set; }
    public string? TenantHandle { get; private set; }
    public string? TenantName { get; private set; }
    public string? TenantStatus { get; private set; }
    public string? PartitionId { get; private set; }
    public bool Consistent { get; private set; }
    public bool IncludesAudit { get; private set; }
    public List<Source> Sources { get; } = [];
    public List<NotExported> NotExportedSources { get; } = [];
    public List<Entry> Entries { get; } = [];
    public long FilesCount { get; private set; }
    public long FilesBytes { get; private set; }
    public long FilesMissing { get; private set; }

    /// <summary>True when something the export always writes is missing or of another type.</summary>
    public bool Malformed { get; private set; }

    public static TenantImportManifest Parse(JsonElement root)
    {
        var m = new TenantImportManifest();
        if (root.ValueKind != JsonValueKind.Object)
        {
            m.Malformed = true;
            return m;
        }

        m.Format = m.Text(root, "format");
        m.FormatVersion = m.Number(root, "formatVersion");
        m.CoreVersion = m.Text(root, "coreVersion");
        m.Consistent = m.Flag(root, "consistent");
        m.IncludesAudit = m.Flag(root, "includesAudit");
        if (root.TryGetProperty("tenant", out var tenant) && tenant.ValueKind == JsonValueKind.Object)
        {
            m.TenantHandle = m.Text(tenant, "handle");
            m.TenantName = m.Text(tenant, "name");
            m.TenantStatus = m.Text(tenant, "status");
            m.PartitionId = m.Text(tenant, "partitionId");
        }
        else
        {
            m.Malformed = true;
        }

        m.ReadSources(root);
        m.ReadNotExported(root);
        m.ReadEntries(root);
        m.ReadFiles(root);
        return m;
    }

    private void ReadSources(JsonElement root)
    {
        foreach (var item in Items(root, "sources"))
        {
            var parts = new List<Part>();
            foreach (var part in Items(item, "parts"))
            {
                parts.Add(new Part(Text(part, "path"), Number(part, "rows"), Number(part, "bytes"), Text(part, "sha256")));
            }

            Sources.Add(new Source(Text(item, "name"), Text(item, "documentType", required: false), Text(item, "mode"), Number(item, "rows"), parts));
        }
    }

    private void ReadNotExported(JsonElement root)
    {
        foreach (var item in Items(root, "notExported"))
        {
            NotExportedSources.Add(new NotExported(Text(item, "source"), Number(item, "rows"), Text(item, "reason", required: false)));
        }
    }

    private void ReadEntries(JsonElement root)
    {
        foreach (var item in Items(root, "entries"))
        {
            Entries.Add(new Entry(Text(item, "path"), Number(item, "bytes"), Text(item, "sha256")));
        }
    }

    private void ReadFiles(JsonElement root)
    {
        if (!root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object)
        {
            Malformed = true;
            return;
        }

        FilesCount = Math.Max(0, Number(files, "count") ?? 0);
        FilesBytes = Math.Max(0, Number(files, "bytes") ?? 0);
        FilesMissing = Math.Max(0, Number(files, "missingCount") ?? 0);
    }

    private IEnumerable<JsonElement> Items(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
        {
            Malformed = true;
            return [];
        }

        if (array.GetArrayLength() > TenantImportLimits.MaxEntries)
        {
            Malformed = true;
        }

        return array.EnumerateArray().Take((int)TenantImportLimits.MaxEntries).Where(e =>
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                return true;
            }

            Malformed = true;
            return false;
        });
    }

    private string? Text(JsonElement parent, string name, bool required = true)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                try
                {
                    return value.GetString();
                }
                catch (InvalidOperationException)
                {
                    // Invalid UTF-8 or a lone surrogate in the text: the manifest is not the shape an export writes.
                    Malformed = true;
                    return null;
                }
            }

            if (value.ValueKind == JsonValueKind.Null && !required)
            {
                return null;
            }
        }
        else if (!required)
        {
            return null;
        }

        Malformed = true;
        return null;
    }

    private long? Number(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            return number;
        }

        Malformed = true;
        return null;
    }

    private bool Flag(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        Malformed = true;
        return false;
    }
}

/// <summary>The checks that compare what the manifest says with the zip directory and with itself.</summary>
internal static class TenantImportManifestChecks
{
    private static readonly Regex Hex = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static bool IsSha256(string? value) => value is not null && Hex.IsMatch(value);

    /// <summary>Each entry record is a name this import accepts, listed once, with a size and a hash, and the sizes add up to no more than the cap.</summary>
    public static void CheckEntryRecords(TenantImportManifest m, long maxBytes, TenantImportRefusals refusals)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        Int128 total = 0;
        foreach (var entry in m.Entries)
        {
            if (entry.Path is null || entry.Path == "manifest.json" || !TenantImportEntryNames.IsAllowed(entry.Path) || !seen.Add(entry.Path))
            {
                refusals.Add(TenantImportSentences.BadEntryRecord);
            }

            if (entry.Bytes is null or < 0 || !IsSha256(entry.Sha256))
            {
                refusals.Add(TenantImportSentences.BadEntryNumbers);
            }

            total += entry.Bytes is > 0 ? entry.Bytes.Value : 0;
        }

        if (total > maxBytes)
        {
            refusals.Add(TenantImportSentences.OverCap);
        }
    }

    /// <summary>The manifest's entries equal the zip directory: the same names and the same sizes, none extra and none missing.</summary>
    public static void CompareWithDirectory(
        TenantImportManifest m, IReadOnlyDictionary<string, long> zip, TenantImportRefusals refusals)
    {
        var listed = new Dictionary<string, TenantImportManifest.Entry>(StringComparer.Ordinal);
        foreach (var entry in m.Entries.Where(e => e.Path is not null))
        {
            listed.TryAdd(entry.Path!, entry);
        }

        var inZip = new HashSet<string>(zip.Keys, StringComparer.Ordinal);
        foreach (var (name, size) in zip.Where(z => z.Key != "manifest.json"))
        {
            if (!listed.TryGetValue(name, out var entry))
            {
                refusals.Add(TenantImportSentences.ExtraInZip);
            }
            else if (entry.Bytes != size)
            {
                refusals.Add(TenantImportSentences.SizeDiffers);
            }
        }

        if (listed.Keys.Any(path => !inZip.Contains(path)))
        {
            refusals.Add(TenantImportSentences.MissingFromZip);
        }
    }
}
