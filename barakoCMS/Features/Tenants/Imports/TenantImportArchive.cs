using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>What reading the directory of an archive gave: its entries and its manifest, or fixed sentences saying why not.</summary>
/// <param name="Manifest">The parsed manifest, to be disposed by the caller. Null when the archive was refused.</param>
/// <param name="Entries">Every entry of the zip with its uncompressed size. Empty when the archive was refused before its names were read.</param>
/// <param name="Refusals">Fixed sentences. Never a name, a path or an exception message from the file.</param>
internal sealed record TenantImportArchiveRead(JsonDocument? Manifest, IReadOnlyDictionary<string, long> Entries, IReadOnlyList<string> Refusals)
{
    public bool Readable => Manifest is not null && Refusals.Count == 0;

    public static TenantImportArchiveRead Refuse(params string[] sentences) => new(null, new Dictionary<string, long>(), sentences);
}

/// <summary>The names an archive may hold, and nothing else.</summary>
internal static class TenantImportEntryNames
{
    private static readonly Regex Shape = new(
        @"\A(manifest\.json|members\.ndjson|data/[A-Za-z0-9._-]+/part-[0-9]{4}\.ndjson|files/[A-Za-z0-9._-]+)\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// <c>manifest.json</c>, <c>members.ndjson</c>, <c>data/&lt;folder&gt;/part-NNNN.ndjson</c> or <c>files/&lt;id&gt;</c>, built only of
    /// letters, digits, dot, dash, underscore and one slash between segments, with no empty, <c>.</c> or <c>..</c> segment and
    /// at most 200 characters.
    /// </summary>
    public static bool IsAllowed(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > TenantImportLimits.MaxEntryName || !Shape.IsMatch(name))
        {
            return false;
        }

        return !name.Split('/').Any(segment => segment is "." or "..");
    }
}

/// <summary>
/// Opens an export archive read only: the entry count is read from the end of the file before the zip directory
/// loads, every entry name is checked before any entry is opened, and only <c>manifest.json</c> is ever read.
/// Nothing is extracted to disk.
/// </summary>
internal static class TenantImportArchive
{
    public const string NotAZip = "The file is not a zip archive.";
    public const string TooManyEntries = "The archive holds more entries than an import reads.";
    public const string Unreadable = "The file could not be read as a zip archive.";
    public const string BadName = "An entry has a name this import does not accept.";
    public const string DuplicateName = "Two entries have the same name, or names that differ only in case.";
    public const string NoManifest = "The archive has no manifest.json.";
    public const string ManifestTooLarge = "The manifest is larger than this host reads.";
    public const string ManifestNotJson = "The manifest is not valid JSON.";

    private const uint EndOfDirectory = 0x06054b50;
    private const uint Zip64Locator = 0x07064b50;
    private const uint Zip64EndOfDirectory = 0x06064b50;

    /// <summary>Reads the directory and the manifest. Never throws for what the file holds.</summary>
    /// <param name="file">A seekable read only stream of the archive. Left open.</param>
    /// <param name="manifestLimit">The most bytes the manifest may take, the export's part size.</param>
    public static TenantImportArchiveRead Read(Stream file, long manifestLimit)
    {
        try
        {
            var count = EntryCount(file);
            if (count is null)
            {
                return TenantImportArchiveRead.Refuse(NotAZip);
            }

            if (count > TenantImportLimits.MaxEntries)
            {
                return TenantImportArchiveRead.Refuse(TooManyEntries);
            }

            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            var names = ReadNames(zip, out var problem);
            return problem is not null ? TenantImportArchiveRead.Refuse(problem) : ReadManifest(zip, names, manifestLimit);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException or OverflowException or UnauthorizedAccessException)
        {
            return TenantImportArchiveRead.Refuse(Unreadable);
        }
    }

    /// <summary>
    /// The number of entries the end of central directory record states, from the end of the file and ZIP64 aware. Null when
    /// the file has no such record. Reads at most the last 64 KB and two small records, whatever the file claims.
    /// </summary>
    internal static ulong? EntryCount(Stream file)
    {
        const int record = 22;
        var length = file.Length;
        var take = (int)Math.Min(length, record + ushort.MaxValue);
        if (take < record)
        {
            return null;
        }

        var tail = new byte[take];
        file.Seek(length - take, SeekOrigin.Begin);
        file.ReadExactly(tail);
        for (var i = take - record; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != EndOfDirectory)
            {
                continue;
            }

            var total = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 10));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16));
            if (total != ushort.MaxValue && offset != uint.MaxValue)
            {
                return total;
            }

            return Zip64Count(file, length - take + i) ?? total;
        }

        return null;
    }

    /// <summary>The total entries of the ZIP64 record the locator before the end record points to, or null when there is none.</summary>
    private static ulong? Zip64Count(Stream file, long endRecordAt)
    {
        const int locator = 20;
        const int record = 56;
        if (endRecordAt < locator)
        {
            return null;
        }

        var found = new byte[locator];
        file.Seek(endRecordAt - locator, SeekOrigin.Begin);
        file.ReadExactly(found);
        if (BinaryPrimitives.ReadUInt32LittleEndian(found) != Zip64Locator)
        {
            return null;
        }

        var at = BinaryPrimitives.ReadUInt64LittleEndian(found.AsSpan(8));
        if (file.Length < record || at > (ulong)(file.Length - record))
        {
            return null;
        }

        var header = new byte[record];
        file.Seek((long)at, SeekOrigin.Begin);
        file.ReadExactly(header);
        return BinaryPrimitives.ReadUInt32LittleEndian(header) == Zip64EndOfDirectory
            ? BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32))
            : null;
    }

    /// <summary>The entries by name with their uncompressed sizes. <paramref name="problem"/> is set for a name that is not allowed or that repeats.</summary>
    private static Dictionary<string, long> ReadNames(ZipArchive zip, out string? problem)
    {
        var names = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        problem = null;
        foreach (var entry in zip.Entries)
        {
            if (!TenantImportEntryNames.IsAllowed(entry.FullName))
            {
                problem = BadName;
                return names;
            }

            if (!names.TryAdd(entry.FullName, entry.Length))
            {
                problem = DuplicateName;
                return names;
            }
        }

        return names;
    }

    private static TenantImportArchiveRead ReadManifest(ZipArchive zip, Dictionary<string, long> names, long limit)
    {
        var entry = zip.GetEntry("manifest.json");
        if (entry is null)
        {
            return TenantImportArchiveRead.Refuse(NoManifest);
        }

        if (entry.Length > limit)
        {
            return TenantImportArchiveRead.Refuse(ManifestTooLarge);
        }

        using var bytes = new MemoryStream();
        using (var source = entry.Open())
        {
            // The declared size is not trusted: the read stops one byte past the limit.
            var buffer = new byte[81920];
            int read;
            while ((read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, limit + 1 - bytes.Length))) > 0)
            {
                bytes.Write(buffer, 0, read);
            }
        }

        if (bytes.Length > limit)
        {
            return TenantImportArchiveRead.Refuse(ManifestTooLarge);
        }

        try
        {
            var document = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { MaxDepth = TenantImportLimits.MaxJsonDepth });
            return new TenantImportArchiveRead(document, names, []);
        }
        catch (JsonException)
        {
            return TenantImportArchiveRead.Refuse(ManifestNotJson);
        }
    }
}
