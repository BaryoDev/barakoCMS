using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Models;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>One source of a hand built archive: this host's source by document type, or by name for a table that is no document, and its parts as lines.</summary>
internal sealed record ArchiveSource(Type? Type, string? Name, List<List<string>> Parts)
{
    public static ArchiveSource Of(Type type, params List<string>[] parts) => new(type, null, [.. parts]);

    public static ArchiveSource Table(string name, params List<string>[] parts) => new(null, name, [.. parts]);
}

/// <summary>
/// Builds an archive the way the export writes one, with the parts a test chooses. The manifest takes the hash of each part
/// before <c>tamper</c> changes the bytes that go into the zip, which is how a damaged archive is made.
/// </summary>
internal static class TenantImportTestArchive
{
    public static string Write(
        TenantDocumentInventory inventory, string directory, string handle, IEnumerable<ArchiveSource> sources, string file,
        string? tenantName = null, Func<string, byte[], byte[]>? tamper = null, Func<string, int, int>? declaredRows = null,
        IEnumerable<(Guid Id, byte[] Data)>? files = null)
    {
        var entries = new List<(string Path, byte[] Data, byte[] Original)>();
        var listed = new JsonArray();
        foreach (var spec in sources)
        {
            var source = inventory.Sources.Single(s => spec.Type is not null ? s.DocumentType == spec.Type : s.Name == spec.Name);
            var parts = new JsonArray();
            for (var i = 0; i < spec.Parts.Count; i++)
            {
                var original = Encoding.UTF8.GetBytes(string.Concat(spec.Parts[i].Select(l => l + "\n")));
                // The export writes the members as one file of their own, whose name the plan expects.
                var path = spec.Type == typeof(Membership) && i == 0
                    ? TenantExportPaths.MembersEntry
                    : $"data/{TenantExportPaths.SourceFolder(source.Name)}/part-{i + 1:D4}.ndjson";
                entries.Add((path, tamper?.Invoke(path, original) ?? original, original));
                parts.Add(new JsonObject
                {
                    ["path"] = path, ["rows"] = declaredRows?.Invoke(path, spec.Parts[i].Count) ?? spec.Parts[i].Count,
                    ["bytes"] = original.Length, ["sha256"] = Sha(original),
                });
            }

            listed.Add(new JsonObject
            {
                ["name"] = source.Name,
                ["documentType"] = source.DocumentType?.FullName,
                ["keyKind"] = source.Key.ToString(),
                ["mode"] = inventory.ExportPolicyOf(source)!.Mode.ToString(),
                ["rows"] = spec.Parts.Sum(p => p.Count),
                ["parts"] = parts,
            });
        }

        // The bytes of files, as the export writes them: one entry for each id, named by it.
        var fileList = (files ?? []).ToList();
        foreach (var (id, data) in fileList)
        {
            var path = $"files/{id:D}";
            entries.Add((path, tamper?.Invoke(path, data) ?? data, data));
        }

        var manifest = new JsonObject
        {
            ["format"] = TenantExportArchive.Format,
            ["formatVersion"] = TenantExportArchive.FormatVersion,
            ["coreVersion"] = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion(),
            ["tenant"] = new JsonObject { ["handle"] = handle, ["name"] = tenantName ?? "Imported tenant", ["status"] = "Suspended", ["partitionId"] = handle },
            ["consistent"] = true,
            ["includesAudit"] = false,
            ["sources"] = listed,
            ["notExported"] = new JsonArray(),
            ["files"] = new JsonObject { ["count"] = fileList.Count, ["bytes"] = fileList.Sum(f => (long)f.Data.Length), ["missingCount"] = 0 },
            ["entries"] = new JsonArray([.. entries.Select(e => (JsonNode)new JsonObject
            {
                ["path"] = e.Path, ["bytes"] = e.Original.Length, ["sha256"] = Sha(e.Original),
            })]),
        };

        var target = Path.Combine(directory, file);
        File.Delete(target);
        using (var stream = File.Create(target))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var (path, data, _) in entries)
            {
                using var entry = zip.CreateEntry(path).Open();
                entry.Write(data);
            }

            using var manifestEntry = zip.CreateEntry("manifest.json").Open();
            manifestEntry.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }

        return target;
    }

    public static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
