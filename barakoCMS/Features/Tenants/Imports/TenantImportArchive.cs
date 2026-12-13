using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>What reading the directory of an archive gave: its entries and its manifest, or fixed sentences saying why not.</summary>
/// <param name="Manifest">The parsed manifest, to be disposed by the caller. Null when the archive was refused.</param>
/// <param name="Entries">Every entry of the zip with its uncompressed size. Empty when the archive was refused before its names were read.</param>
/// <param name="Refusals">Fixed sentences. Never a name, a path or an exception message from the file.</param>
/// <param name="ManifestSha256">The SHA-256 of the manifest's bytes as read, in lower case hex. Null when the archive was refused before the manifest was parsed.</param>
internal sealed record TenantImportArchiveRead(
    JsonDocument? Manifest, IReadOnlyDictionary<string, long> Entries, IReadOnlyList<string> Refusals, string? ManifestSha256 = null)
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
    public const string DirectoryTooLarge = "The zip directory is larger than this host reads.";
    public const string DirectoryMismatch = "The zip directory does not hold the entries its end record states.";
    public const string AmbiguousEnd = "The end record of the zip is ambiguous.";
    public const string Unreadable = "The file could not be read as a zip archive.";
    public const string BadName = "An entry has a name this import does not accept.";
    public const string DuplicateName = "Two entries have the same name, or names that differ only in case.";
    public const string NoManifest = "The archive has no manifest.json.";
    public const string ManifestTooLarge = "The manifest is larger than this host reads.";
    public const string ManifestNotJson = "The manifest is not valid JSON.";

    /// <summary>The token is looked at once in this many headers or names (a mask, so 4096).</summary>
    private const ulong CancelEvery = 0xFFF;

    private const uint CentralHeader = 0x02014b50;
    private const uint EndOfDirectory = 0x06054b50;
    private const uint Zip64Locator = 0x07064b50;
    private const uint Zip64EndOfDirectory = 0x06064b50;

    /// <summary>Reads the directory and the manifest. Never throws for what the file holds.</summary>
    /// <param name="file">A seekable read only stream of the archive. Left open.</param>
    /// <param name="manifestLimit">The most bytes the manifest may take, the export's part size.</param>
    /// <param name="ct">Checked every few thousand headers and names. A cancelled read throws <see cref="OperationCanceledException"/>.</param>
    public static TenantImportArchiveRead Read(Stream file, long manifestLimit, CancellationToken ct = default)
    {
        var (read, zip) = ReadOpen(file, manifestLimit, ct);
        zip?.Dispose();
        return read;
    }

    /// <summary>
    /// <see cref="Read"/> that hands back the zip it parsed, so a caller that goes on to read entries does not parse the
    /// directory a second time. The zip is null when the archive was refused, and the caller disposes it otherwise.
    /// </summary>
    public static (TenantImportArchiveRead Read, ZipArchive? Zip) ReadOpen(Stream file, long manifestLimit, CancellationToken ct = default)
    {
        ZipArchive? zip = null;
        try
        {
            var (directory, problem) = Locate(file);
            problem ??= directory is { } found ? CheckDirectory(file, found, ct) : NotAZip;
            if (problem is not null)
            {
                return (TenantImportArchiveRead.Refuse(problem), null);
            }

            zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            var names = ReadNames(zip, ct, out problem);
            var read = problem is not null ? TenantImportArchiveRead.Refuse(problem) : ReadManifest(zip, names, manifestLimit);
            if (!read.Readable)
            {
                zip.Dispose();
                return (read, null);
            }

            return (read, zip);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException or OverflowException or UnauthorizedAccessException)
        {
            zip?.Dispose();
            return (TenantImportArchiveRead.Refuse(Unreadable), null);
        }
        catch
        {
            zip?.Dispose();
            throw;
        }
    }

    /// <summary>Where the central directory is, how many headers the end record says it holds, and where it has to end: at the end record or the ZIP64 record.</summary>
    internal readonly record struct DirectoryLocation(ulong Offset, ulong Size, ulong Count, ulong EndsAt);

    /// <summary>The fields of a ZIP64 end of central directory record that an end record is compared with.</summary>
    private readonly record struct Zip64Record(uint Disk, uint DirectoryDisk, ulong OnDisk, ulong Total, ulong Size, ulong Offset, ulong At);

    /// <summary>
    /// The central directory's place and size from the end of central directory record, ZIP64 aware, reading at most the last 64 KB and
    /// two small records whatever the file claims. A null directory with no sentence means the file has no such record. A ZIP64 marker
    /// with no valid ZIP64 locator and record is a refusal, and so is an end record that is ambiguous (see <see cref="Resolve"/>).
    /// </summary>
    internal static (DirectoryLocation? Directory, string? Problem) Locate(Stream file)
    {
        const int record = 22;
        var length = file.Length;
        var take = (int)Math.Min(length, record + ushort.MaxValue);
        if (take < record)
        {
            return (null, null);
        }

        var tail = new byte[take];
        file.Seek(length - take, SeekOrigin.Begin);
        file.ReadExactly(tail);
        for (var i = take - record; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EndOfDirectory)
            {
                return Resolve(file, tail.AsSpan(i, record), length - take + i);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// One reading of the end record. The disk numbers are 0 (0xFFFF only as a ZIP64 marker), the entries on this disk are all of them,
    /// a ZIP64 locator is there only when a marker asks for it, and every field that is not a marker equals its ZIP64 value.
    /// </summary>
    private static (DirectoryLocation? Directory, string? Problem) Resolve(Stream file, ReadOnlySpan<byte> end, long endAt)
    {
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]);
        var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[6..]);
        var onDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
        var total = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        var marked = total == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue;
        if (!marked)
        {
            return HasLocator(file, endAt) || disk != 0 || directoryDisk != 0 || onDisk != total
                ? (null, AmbiguousEnd)
                : (new DirectoryLocation(offset, size, total, (ulong)endAt), null);
        }

        if (Zip64Directory(file, endAt) is not { } z)
        {
            return (null, Unreadable);
        }

        var agrees = (disk is 0 or ushort.MaxValue) && (directoryDisk is 0 or ushort.MaxValue) && z.Disk == 0 && z.DirectoryDisk == 0
                     && z.OnDisk == z.Total && (onDisk == ushort.MaxValue || onDisk == z.OnDisk)
                     && (total == ushort.MaxValue || total == z.Total) && (size == uint.MaxValue || size == z.Size)
                     && (offset == uint.MaxValue || offset == z.Offset);
        return agrees ? (new DirectoryLocation(z.Offset, z.Size, z.Total, z.At), null) : (null, AmbiguousEnd);
    }

    /// <summary>Whether a ZIP64 locator sits where it would before the end record, valid or not.</summary>
    private static bool HasLocator(Stream file, long endRecordAt)
    {
        if (endRecordAt < 20)
        {
            return false;
        }

        var signature = new byte[4];
        file.Seek(endRecordAt - 20, SeekOrigin.Begin);
        file.ReadExactly(signature);
        return BinaryPrimitives.ReadUInt32LittleEndian(signature) == Zip64Locator;
    }

    /// <summary>The ZIP64 record the locator before the end record points to, or null when there is no valid one.</summary>
    private static Zip64Record? Zip64Directory(Stream file, long endRecordAt)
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
        if (BinaryPrimitives.ReadUInt32LittleEndian(found) != Zip64Locator
            || BinaryPrimitives.ReadUInt32LittleEndian(found.AsSpan(4)) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(found.AsSpan(16)) != 1)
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
            ? new Zip64Record(
                BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16)),
                BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20)),
                BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24)),
                BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32)),
                BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(40)),
                BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(48)),
                at)
            : null;
    }

    /// <summary>
    /// Refuses a directory that states too many entries or is too large, then counts the real headers with a fixed buffer, so a count
    /// the end record understates is found before <see cref="ZipArchive"/> loads them. Null when the directory is what it says.
    /// </summary>
    private static string? CheckDirectory(Stream file, DirectoryLocation directory, CancellationToken ct)
    {
        if (directory.Count > TenantImportLimits.MaxEntries)
        {
            return TooManyEntries;
        }

        if (directory.Size > TenantImportLimits.MaxDirectoryBytes)
        {
            return DirectoryTooLarge;
        }

        if (directory.Offset > (ulong)file.Length || directory.Size > (ulong)file.Length - directory.Offset)
        {
            return Unreadable;
        }

        if (directory.Offset + directory.Size != directory.EndsAt)
        {
            return DirectoryMismatch;
        }

        const int header = 46;
        var buffer = new byte[header];
        var at = (long)directory.Offset;
        var end = at + (long)directory.Size;
        ulong count = 0;
        while (at < end)
        {
            if (end - at < header)
            {
                return DirectoryMismatch;
            }

            file.Seek(at, SeekOrigin.Begin);
            file.ReadExactly(buffer);
            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != CentralHeader)
            {
                return DirectoryMismatch;
            }

            var name = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(28));
            if (name > TenantImportLimits.MaxEntryName)
            {
                return BadName;
            }

            if (++count > TenantImportLimits.MaxEntries)
            {
                return TooManyEntries;
            }

            if ((count & CancelEvery) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (count > directory.Count)
            {
                return DirectoryMismatch;
            }

            at += header + name + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(30)) + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(32));
        }

        return at == end && count == directory.Count ? null : DirectoryMismatch;
    }

    /// <summary>The entries by name with their uncompressed sizes. <paramref name="problem"/> is set for a name that is not allowed or that repeats.</summary>
    private static Dictionary<string, long> ReadNames(ZipArchive zip, CancellationToken ct, out string? problem)
    {
        var names = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        problem = null;
        ulong seen = 0;
        foreach (var entry in zip.Entries)
        {
            if ((++seen & CancelEvery) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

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
            var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length), new JsonDocumentOptions { MaxDepth = TenantImportLimits.MaxJsonDepth });
            return new TenantImportArchiveRead(document, names, [], Convert.ToHexStringLower(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length))));
        }
        catch (JsonException)
        {
            return TenantImportArchiveRead.Refuse(ManifestNotJson);
        }
    }
}
