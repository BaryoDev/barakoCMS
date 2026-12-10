using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using barakoCMS.Features.Tenants.TenantDocuments;

namespace barakoCMS.Features.Tenants.Exports;

/// <summary>
/// Turns a stored document into one line of a part: the bytes the store holds, with the fields the
/// policy drops left out and no line break in it.
/// </summary>
internal static class TenantExportLines
{
    /// <summary>
    /// The line for <paramref name="document"/>. A document with no dropped field and no line break is
    /// returned as it is, byte for byte. One that has either is written again, compact, with every other
    /// property copied as it was. Each dropped field that was present is counted once in <paramref name="redacted"/>.
    /// </summary>
    public static byte[] Prepare(
        byte[] document, IReadOnlyList<string> dropFields, Dictionary<string, long> redacted,
        Func<JsonObject, IReadOnlyCollection<string>>? redactor = null)
    {
        if (redactor is not null)
        {
            document = Redact(document, redactor, redacted);
        }

        var hasBreak = Array.IndexOf(document, (byte)'\n') >= 0 || Array.IndexOf(document, (byte)'\r') >= 0;
        if (dropFields.Count == 0 && !hasBreak)
        {
            return document;
        }

        using var parsed = JsonDocument.Parse(document);
        if (parsed.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("A stored row is not a JSON object.");
        }

        var dropsHere = dropFields.Count > 0 && parsed.RootElement.EnumerateObject()
            .Any(p => dropFields.Contains(p.Name, StringComparer.OrdinalIgnoreCase));
        if (!dropsHere && !hasBreak)
        {
            return document;
        }

        using var buffer = new MemoryStream(document.Length);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in parsed.RootElement.EnumerateObject())
            {
                if (dropFields.Contains(property.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var name = dropFields.First(f => string.Equals(f, property.Name, StringComparison.OrdinalIgnoreCase));
                    redacted[name] = redacted.GetValueOrDefault(name) + 1;
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Runs the redactor over the parsed document and returns the document unchanged when it took nothing out.</summary>
    private static byte[] Redact(byte[] document, Func<JsonObject, IReadOnlyCollection<string>> redactor, Dictionary<string, long> redacted)
    {
        var (node, labels) = RedactParsed(document, redactor);
        if (labels.Count == 0)
        {
            return document;
        }

        foreach (var label in labels)
        {
            redacted[label] = redacted.GetValueOrDefault(label) + 1;
        }

        return Encoding.UTF8.GetBytes(node.ToJsonString(Compact));
    }

    /// <summary>
    /// The redactors look names up without regard to case, so a camel case document is still redacted. That parse throws
    /// for a dictionary with two keys that differ only by case, which a tenant can store, so such a document is parsed again
    /// with names compared exactly and both keys are redacted. A document that cannot be read either way stops the
    /// export, because it cannot be shown to hold no secret.
    /// </summary>
    private static (JsonObject Node, IReadOnlyCollection<string> Labels) RedactParsed(
        byte[] document, Func<JsonObject, IReadOnlyCollection<string>> redactor)
    {
        try
        {
            var node = Parse(document, TenantExportRedactors.CaseInsensitive);
            return (node, redactor(node));
        }
        catch (ArgumentException)
        {
            // Two keys that differ only by case. Falls through to the exact parse.
        }

        try
        {
            var node = Parse(document, new JsonNodeOptions());
            return (node, redactor(node));
        }
        catch (ArgumentException)
        {
            throw new TenantExportStopException(TenantExportMessages.UnreadableDocument);
        }
    }

    private static JsonObject Parse(byte[] document, JsonNodeOptions options) =>
        JsonNode.Parse(document, options) as JsonObject ?? throw new InvalidOperationException("A stored row is not a JSON object.");

    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The SHA-256 of the bytes as lower case hex.</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

/// <summary>A part being written: a file in the work folder that only exists under its final name once it is closed.</summary>
internal sealed class TenantExportPartFile : IDisposable
{
    private readonly string _finalPath;
    private readonly string _openPath;
    private readonly string _entryPath;
    private readonly FileStream _stream;
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public TenantExportPartFile(string finalPath, string entryPath)
    {
        _finalPath = finalPath;
        _openPath = finalPath + ".open";
        _entryPath = entryPath;
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        _stream = new FileStream(_openPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan);
    }

    public long Rows { get; private set; }

    public long Bytes { get; private set; }

    /// <summary>Writes one document and its line break.</summary>
    public void Write(byte[] line)
    {
        _stream.Write(line);
        _stream.WriteByte((byte)'\n');
        _hash.AppendData(line);
        _hash.AppendData("\n"u8);
        Bytes += line.Length + 1;
        Rows++;
    }

    /// <summary>Flushes, renames to the final name and returns the part as the job records it.</summary>
    public TenantExportPart Close()
    {
        _stream.Flush(flushToDisk: true);
        _stream.Dispose();
        File.Move(_openPath, _finalPath, overwrite: true);
        return new TenantExportPart
        {
            Path = _entryPath,
            Rows = Rows,
            Bytes = Bytes,
            Sha256 = Convert.ToHexStringLower(_hash.GetHashAndReset()),
        };
    }

    public void Dispose()
    {
        _stream.Dispose();
        _hash.Dispose();
        try
        {
            File.Delete(_openPath);
        }
        catch (IOException)
        {
            // A file the next attempt truncates anyway.
        }
    }
}

/// <summary>The text of what an export says to people, so a message is never built from an exception.</summary>
internal static class TenantExportMessages
{
    public const string Retrying = "A run failed. The export will be tried again from the last part it finished.";
    public const string Failed = "The export failed and was stopped. Start a new one.";
    public const string OverCap = "The archive would be larger than the limit this deployment allows (Tenants:Export:MaxBytes), so it was stopped.";
    public const string UnknownContentType = "An entry has a content type with no definition, so its token fields cannot be left out and the export was stopped.";
    public const string UnreadableDocument = "A stored document repeats a key, so it cannot be checked for secrets and the export was stopped.";
    public const string TenantGone = "The tenant was erased, so the export was stopped.";
    public const string NoDisk = "There is not enough free space for the archive, so the export was stopped.";
    public const string NotConfigured = "Tenant export is not configured on this deployment. Set Tenants:Export:Directory to a folder on a volume.";
    public const string Expired = "The archive was removed and cannot be downloaded.";

    public static string Utf8(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
}

/// <summary>An export that cannot go on and should not be tried again, with the fixed text its status shows.</summary>
internal sealed class TenantExportStopException(string message) : Exception(message)
{
}

/// <summary>The export was cancelled while it ran, so the run ends without writing over the cancel.</summary>
internal sealed class TenantExportCancelledException : Exception
{
}
