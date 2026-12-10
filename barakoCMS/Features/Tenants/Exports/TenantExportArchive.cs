using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using barakoCMS.Features.Monitoring.Meta;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Builds the zip from the closed parts and entries in the work folder, entry by entry from files, so no
/// entry is held in memory. The manifest is written last and carries the hash of every other entry.
/// </summary>
internal static class TenantExportArchive
{
    public const string Format = "barako.tenant-export";
    public const int FormatVersion = 1;

    /// <summary>One entry as it went into the zip.</summary>
    internal sealed record Entry(string Path, long Bytes, string Sha256);

    public static async Task BuildAsync(
        string work, string archivePath, TenantExportJob job, Tenant tenant, TenantDocumentInventory inventory,
        DateTimeOffset exportedAt, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        var written = new List<Entry>();
        await using (var file = new FileStream(archivePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (var (name, path, expected) in EntriesOf(work, job))
            {
                var entry = await CopyAsync(zip, name, path, exportedAt, ct);
                if (expected is not null && !string.Equals(expected, entry.Sha256, StringComparison.Ordinal))
                {
                    throw new TenantExportStopException("A part changed on disk after it was closed, so the export was stopped.");
                }

                written.Add(entry);
            }

            var manifest = zip.CreateEntry(TenantExportPaths.ManifestEntry, CompressionLevel.Optimal);
            manifest.LastWriteTime = exportedAt;
            await using var stream = manifest.Open();
            await WriteManifestAsync(stream, job, tenant, inventory, written, exportedAt, ct);
        }
    }

    /// <summary>The SHA-256 of a file as lower case hex, read in blocks.</summary>
    public static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    /// <summary>The archive's entries in a fixed order: the parts of each source as the job lists them, then what the modules wrote.</summary>
    private static IEnumerable<(string Name, string Path, string? Sha256)> EntriesOf(string work, TenantExportJob job)
    {
        foreach (var part in job.Sources.Where(s => s.Written).SelectMany(s => s.Parts))
        {
            yield return (part.Path, Path.Combine(work, part.Path.Replace('/', Path.DirectorySeparatorChar)), part.Sha256);
        }

        var entries = Path.Combine(work, "entries");
        if (Directory.Exists(entries))
        {
            foreach (var path in Directory.EnumerateFiles(entries, "*", SearchOption.AllDirectories)
                         .Select(f => (Full: f, Name: Path.GetRelativePath(entries, f).Replace(Path.DirectorySeparatorChar, '/')))
                         .OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                yield return (path.Name, path.Full, null);
            }
        }
    }

    private static async Task<Entry> CopyAsync(ZipArchive zip, string name, string path, DateTimeOffset exportedAt, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        entry.LastWriteTime = exportedAt;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytes = 0;
        await using var target = entry.Open();
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            bytes += read;
        }

        return new Entry(name, bytes, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static async Task WriteManifestAsync(
        Stream stream, TenantExportJob job, Tenant tenant, TenantDocumentInventory inventory,
        IReadOnlyList<Entry> entries, DateTimeOffset exportedAt, CancellationToken ct)
    {
        await using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteString("format", Format);
        writer.WriteNumber("formatVersion", FormatVersion);
        writer.WriteString("coreVersion", barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion());
        writer.WriteNumber("apiContract", ApiContract.Version);
        writer.WriteString("exportedAt", exportedAt);
        writer.WriteStartObject("tenant");
        writer.WriteString("handle", tenant.Slug);
        writer.WriteString("name", tenant.Name);
        writer.WriteString("status", tenant.Status.ToString());
        writer.WriteString("partitionId", TenantScopes.TenantIdFor(tenant.Slug));
        writer.WriteEndObject();
        writer.WriteBoolean("consistent", job.Consistent);
        writer.WriteBoolean("includesAudit", job.IncludeAudit);

        WriteSources(writer, job, inventory);
        WriteNotExported(writer, job);
        WriteRedacted(writer, job);
        WriteFiles(writer, job, entries);
        writer.WriteStartArray("order");
        foreach (var source in job.Sources.Where(s => s.Written))
        {
            writer.WriteStringValue(source.Name);
        }

        writer.WriteEndArray();
        writer.WriteStartArray("entries");
        foreach (var entry in entries)
        {
            writer.WriteStartObject();
            writer.WriteString("path", entry.Path);
            writer.WriteNumber("bytes", entry.Bytes);
            writer.WriteString("sha256", entry.Sha256);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
        await writer.FlushAsync(ct);
    }

    private static void WriteSources(Utf8JsonWriter writer, TenantExportJob job, TenantDocumentInventory inventory)
    {
        writer.WriteStartArray("sources");
        foreach (var source in job.Sources.Where(s => s.Written))
        {
            writer.WriteStartObject();
            writer.WriteString("name", source.Name);
            writer.WriteString("documentType", source.DocumentType);
            writer.WriteString("keyKind", source.KeyKind);
            writer.WriteString("mode", source.Projected ? nameof(TenantExportMode.IncludeProjected) : nameof(TenantExportMode.Include));
            writer.WriteNumber("rows", source.Done);
            writer.WriteStartArray("parts");
            foreach (var part in source.Parts)
            {
                writer.WriteStartObject();
                writer.WriteString("path", part.Path);
                writer.WriteNumber("rows", part.Rows);
                writer.WriteNumber("bytes", part.Bytes);
                writer.WriteString("sha256", part.Sha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteNotExported(Utf8JsonWriter writer, TenantExportJob job)
    {
        writer.WriteStartArray("notExported");
        foreach (var source in job.Sources.Where(s => !s.Written))
        {
            writer.WriteStartObject();
            writer.WriteString("source", source.Name);
            writer.WriteNumber("rows", source.Total);
            writer.WriteString("reason", source.Reason);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteRedacted(Utf8JsonWriter writer, TenantExportJob job)
    {
        writer.WriteStartArray("redactedFields");
        foreach (var source in job.Sources.Where(s => s.Written))
        {
            foreach (var (field, rows) in source.Redacted.OrderBy(r => r.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("type", source.DocumentType ?? source.Name);
                writer.WriteString("field", field);
                writer.WriteNumber("rows", rows);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
    }

    private static void WriteFiles(Utf8JsonWriter writer, TenantExportJob job, IReadOnlyList<Entry> entries)
    {
        var files = entries.Where(e => e.Path.StartsWith("files/", StringComparison.Ordinal)).ToList();
        writer.WriteStartObject("files");
        writer.WriteNumber("count", files.Count);
        writer.WriteNumber("bytes", files.Sum(f => f.Bytes));
        writer.WriteNumber("missingCount", job.MissingCount);
        writer.WriteStartArray("missing");
        foreach (var name in job.Missing)
        {
            writer.WriteStringValue(name);
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
