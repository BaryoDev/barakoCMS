using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using Microsoft.Net.Http.Headers;

namespace BarakoCMS.Files;

internal sealed partial class FileStore
{
    private const string OctetStream = "application/octet-stream";
    private const int MaxImportedFileName = 255;

    public bool CanImport => true;

    /// <summary>
    /// Stores one file of a tenant archive. The record is saved before the bytes are put, so bytes
    /// are never written that no record names, and a call after a crash between the two finds the
    /// record and puts the bytes again under the same key.
    /// </summary>
    public async Task<FileImportResult> ImportAsync(FileToImport file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Content);
        RefuseStagedWork(nameof(ImportAsync));

        if (file.Id == Guid.Empty)
        {
            throw new ArgumentException("A file to import needs an id.", nameof(file));
        }

        if (SkippedBySize(file) is { } skipped)
        {
            return skipped;
        }

        if (await ReadExpectedAsync(file, cancellationToken) is not { } buffer)
        {
            return new FileImportResult(FileImportOutcome.Changed);
        }

        var size = (int)file.ExpectedBytes;
        var (contentType, typeReset) = ImportedType(file.ContentType, buffer, size);
        var fileName = ImportedName(file.FileName);

        if (await ScanImportAsync(file, fileName, contentType, buffer, size, cancellationToken) is { } refused)
        {
            return refused;
        }

        var key = FileKeys.ForImport(file.IsPublic, ExtensionOf(contentType), tenant.Slug, file.Id);
        var existing = await session.LoadAsync<StoredFile>(file.Id, cancellationToken);
        if (existing is not null && !string.Equals(existing.StorageKey, key, StringComparison.Ordinal))
        {
            return new FileImportResult(FileImportOutcome.Conflict);
        }

        // A record already there is written to the storage it names, not to the one new files go to now,
        // which can be another since the first call. A storage that cannot be built throws and the run
        // retries: the bytes are never written under another provider's record.
        var target = existing is null
            ? await storage.ForNewFilesAsync(cancellationToken)
            : await storage.ForRemovalAsync(existing, cancellationToken);
        var record = existing ?? await SaveImportedRecordAsync(file, fileName, contentType, key, target, buffer, size, cancellationToken);
        await PutImportedAsync(target, record, buffer, size, cancellationToken);

        return new FileImportResult(
            existing is null ? FileImportOutcome.Stored : FileImportOutcome.AlreadyStored, typeReset, Info(record));
    }

    /// <summary>The skip for a size the manifest gives, decided before the stream is touched.</summary>
    private static FileImportResult? SkippedBySize(FileToImport file)
    {
        if (file.ExpectedBytes < 0)
        {
            return new FileImportResult(FileImportOutcome.Changed);
        }

        if (file.ExpectedBytes == 0)
        {
            return new FileImportResult(FileImportOutcome.SkippedEmpty);
        }

        return file.ExpectedBytes > UploadTypes.MaxBytes ? new FileImportResult(FileImportOutcome.SkippedTooLarge) : null;
    }

    /// <summary>
    /// The file's bytes in one buffer when they are exactly the size and the hash the manifest gives,
    /// else null. At most one byte more than the manifest's size is read, however long the stream is,
    /// and the stream's own length is never asked.
    /// </summary>
    private static async Task<byte[]?> ReadExpectedAsync(FileToImport file, CancellationToken ct)
    {
        var size = (int)file.ExpectedBytes;
        var buffer = new byte[size + 1];
        var read = await file.Content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (read != size)
        {
            return null;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, size)));
        return string.Equals(hash, file.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ? buffer : null;
    }

    /// <summary>
    /// The declared type when it is an allowed one and the bytes carry its signature, as an upload
    /// requires, else <c>application/octet-stream</c>. The flag is set when that changes what the
    /// archive declared.
    /// </summary>
    private static (string Type, bool Reset) ImportedType(string? declared, byte[] buffer, int size)
    {
        if (UploadTypes.Allowed(declared) is { } allowed
            && UploadTypes.Matches(allowed, buffer.AsSpan(0, Math.Min(size, UploadTypes.HeadLength))))
        {
            return (allowed, false);
        }

        var wasOctetStream = MediaTypeHeaderValue.TryParse(declared, out var parsed)
            && parsed.MediaType.Equals(OctetStream, StringComparison.OrdinalIgnoreCase);
        return (OctetStream, !wasOctetStream);
    }

    private static string ExtensionOf(string contentType) =>
        contentType == OctetStream ? ".bin" : UploadTypes.Extension(contentType);

    /// <summary>
    /// A refusal for a file the scanner did not pass, or null to store it. An infected file leaves the
    /// audit row an upload leaves. A scanner that did not answer leaves none, since the same call is made again.
    /// </summary>
    private async Task<FileImportResult?> ScanImportAsync(
        FileToImport file, string fileName, string contentType, byte[] buffer, int size, CancellationToken ct)
    {
        if (!scanner.Configured)
        {
            return null;
        }

        ScanResult scan;
        using (var forScanning = new MemoryStream(buffer, 0, size, writable: false))
        {
            scan = await scanner.ScanAsync(forScanning, ct);
        }

        if (scan.Verdict == ScanVerdict.Clean)
        {
            return null;
        }

        if (scan.Verdict != ScanVerdict.Infected)
        {
            return new FileImportResult(FileImportOutcome.ScannerUnavailable);
        }

        var once = new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"barakocms:file.refused:{tenant.Slug}:{file.Id:N}"))[..16]);
        await RecordRefusalAsync(fileName, contentType, size, file.Owner, suppliedBy: null, scan, ct, once);
        return new FileImportResult(FileImportOutcome.SkippedInfected);
    }

    /// <summary>Writes the record of a file that has no bytes yet, naming <paramref name="target"/>.</summary>
    private async Task<StoredFile> SaveImportedRecordAsync(
        FileToImport file, string fileName, string contentType, string key, IFileStorage target, byte[] buffer, int size, CancellationToken ct)
    {
        var dimensions = ImageDimensions.Read(contentType, buffer, size);
        var record = new StoredFile
        {
            Id = file.Id,
            FileName = fileName,
            ContentType = contentType,
            Size = size,
            Width = dimensions?.Width,
            Height = dimensions?.Height,
            Provider = target.Provider,
            StorageKey = key,
            IsPublic = file.IsPublic,
            PublicUrl = target.PublicUrl(key, file.IsPublic),
            Alt = ImportedText(file.Alt, Features.Update.Validator.MaxAlt),
            Caption = ImportedText(file.Caption, Features.Update.Validator.MaxCaption),
            UploadedBy = file.Owner,
            CreatedAt = ImportedCreatedAt(file.CreatedAt),
        };
        session.Store(record);
        await session.SaveChangesAsync(ct);
        return record;
    }

    /// <summary>Puts the bytes under the key the record names. A public address the storage gives that the record lacks is written to it.</summary>
    private async Task PutImportedAsync(IFileStorage target, StoredFile record, byte[] buffer, int size, CancellationToken ct)
    {
        StoredObjectRef stored;
        using (var content = new MemoryStream(buffer, 0, size, writable: false))
        {
            stored = await target.PutAsync(content, record.StorageKey, record.ContentType, record.IsPublic, ct);
        }

        if (!string.Equals(stored.PublicUrl, record.PublicUrl, StringComparison.Ordinal))
        {
            record.PublicUrl = stored.PublicUrl;
            session.Store(record);
            await session.SaveChangesAsync(ct);
        }
    }

    /// <summary>The name an archive gave, as the part after the last separator of either kind, without control characters.</summary>
    private static string ImportedName(string? name)
    {
        var cleaned = ImportedText((name ?? string.Empty).Split('/', '\\')[^1], MaxImportedFileName);
        return string.IsNullOrEmpty(cleaned) || cleaned is "." or ".." ? "file" : cleaned;
    }

    /// <summary>
    /// Text from an archive, cleaned as the tenant import cleans any text it stores: control, format, separator, unassigned
    /// and private-use characters and unpaired surrogates are dropped, then it is trimmed and cut, and it is null when nothing is left.
    /// </summary>
    private static string? ImportedText(string? value, int max)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var text = new StringBuilder(Math.Min(value.Length, max + 1));
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                text.Append(c).Append(value[++i]);
            }
            else if (!char.IsSurrogate(c) && !IsHidden(c))
            {
                text.Append(c);
            }
        }

        var trimmed = text.ToString().Trim();
        if (trimmed.Length > max)
        {
            trimmed = trimmed[..max];
            if (char.IsHighSurrogate(trimmed[^1]))
            {
                trimmed = trimmed[..^1];
            }
        }

        return trimmed.Length == 0 ? null : trimmed;
    }

    private static bool IsHidden(char c) =>
        char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse;

    private static DateTime ImportedCreatedAt(DateTime? given)
    {
        var now = DateTime.UtcNow;
        if (given is not { } at)
        {
            return now;
        }

        var utc = at.Kind switch
        {
            DateTimeKind.Local => at.ToUniversalTime(),
            DateTimeKind.Unspecified => DateTime.SpecifyKind(at, DateTimeKind.Utc),
            _ => at,
        };
        return utc > now ? now : utc;
    }
}
