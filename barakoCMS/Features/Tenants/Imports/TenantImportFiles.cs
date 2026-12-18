using System.IO.Compression;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// One line of the <c>StoredFile</c> source as the import reads it: the nine names it uses and nothing else. The line's provider,
/// storage key, public address, size, image size and variant width are never read, because none of them can be trusted from a file.
/// </summary>
/// <param name="Id">The file's id. Never empty.</param>
/// <param name="FileName">The name the line gives, not yet cleaned. Empty when the line has none.</param>
/// <param name="ContentType">The type the line declares, which the file store keeps only when the bytes are that type.</param>
/// <param name="IsPublic">Whether the line says anyone may download the file.</param>
/// <param name="Alt">The text a screen reader says, not yet cleaned.</param>
/// <param name="Caption">The text shown beside the file, not yet cleaned.</param>
/// <param name="UploadedBy">The account the line names as the owner. Kept only for a member of the handle.</param>
/// <param name="CreatedAt">When the line says the file was stored. The file store cuts it to now.</param>
/// <param name="ParentFileId">Set for a cached resize, which the import leaves out.</param>
internal sealed record TenantImportFileLine(
    Guid Id, string FileName, string? ContentType, bool IsPublic, string? Alt, string? Caption, Guid UploadedBy, DateTime? CreatedAt, Guid? ParentFileId)
{
    private static readonly HashSet<string> Names =
        new(["Id", "FileName", "ContentType", "IsPublic", "Alt", "Caption", "UploadedBy", "CreatedAt", "ParentFileId"], StringComparer.Ordinal);

    /// <summary>
    /// Reads a line over <see cref="Utf8JsonReader"/> with an allow list. A name that is not listed is skipped unread. A name twice, a value of
    /// another type than the export writes or a time that is not a time stops the job with <see cref="TenantImportMessages.BadRow"/>, and a
    /// missing or empty id with <see cref="TenantImportMessages.BadRowId"/>.
    /// </summary>
    public static TenantImportFileLine Read(ReadOnlySpan<byte> json)
    {
        try
        {
            return Parse(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            // Never the exception: the reader's text can quote the line.
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }
    }

    private static TenantImportFileLine Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = TenantImportLimits.MaxRowDepth });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var (id, name, type, isPublic, alt, caption, owner, created, parent) =
            (Guid.Empty, string.Empty, (string?)null, false, (string?)null, (string?)null, Guid.Empty, (DateTime?)null, (Guid?)null);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var property = reader.GetString()!;
            reader.Read();
            if (!Names.Contains(property))
            {
                reader.Skip();
                continue;
            }

            if (!seen.Add(property))
            {
                throw new TenantImportStopException(TenantImportMessages.BadRow);
            }

            switch (property)
            {
                case "Id": id = ReadId(ref reader, nullable: false) ?? Guid.Empty; break;
                case "FileName": name = ReadText(ref reader) ?? string.Empty; break;
                case "ContentType": type = ReadText(ref reader); break;
                case "IsPublic": isPublic = ReadFlag(ref reader); break;
                case "Alt": alt = ReadText(ref reader); break;
                case "Caption": caption = ReadText(ref reader); break;
                case "UploadedBy": owner = ReadId(ref reader, nullable: true) ?? Guid.Empty; break;
                case "CreatedAt": created = ReadTime(ref reader); break;
                default: parent = ReadId(ref reader, nullable: true); break;
            }
        }

        // A file that has no id, or the empty one, is not a file this host can name. The store would throw for it, so it is a stop here.
        if (id == Guid.Empty)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRowId);
        }

        return new TenantImportFileLine(id, name, type, isPublic, alt, caption, owner, created, parent);
    }

    private static Guid? ReadId(ref Utf8JsonReader reader, bool nullable)
    {
        if (reader.TokenType == JsonTokenType.Null && nullable)
        {
            return null;
        }

        return reader.TokenType == JsonTokenType.String && reader.TryGetGuid(out var id) ? id : throw new TenantImportStopException(TenantImportMessages.BadRow);
    }

    private static string? ReadText(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new TenantImportStopException(TenantImportMessages.BadRow),
    };

    private static bool ReadFlag(ref Utf8JsonReader reader) => reader.TokenType switch
    {
        JsonTokenType.True => true,
        JsonTokenType.False => false,
        _ => throw new TenantImportStopException(TenantImportMessages.BadRow),
    };

    private static DateTime? ReadTime(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        return reader.TokenType == JsonTokenType.String && reader.TryGetDateTime(out var time)
            ? time
            : throw new TenantImportStopException(TenantImportMessages.BadRow);
    }
}

/// <summary>
/// What the file lines of one chunk share: the scope the file store works in, the archive's file entries, the ids the chunk has seen,
/// the uploaders it has judged and the bytes of the entries it has opened. Disposed when the chunk is.
/// </summary>
internal sealed class TenantImportFileChunk(TenantImportFileHost host, string handle, ZipArchive zip, IReadOnlyDictionary<string, TenantImportManifest.Entry> entries) : IDisposable
{
    private IServiceScope? _scope;

    public ZipArchive Zip => zip;

    public IReadOnlyDictionary<string, TenantImportManifest.Entry> Entries => entries;

    /// <summary>The ids this chunk has read a line for. A second line for one of them stops the job.</summary>
    public HashSet<Guid> Ids { get; } = [];

    /// <summary>Whether the handle holds a membership for an uploader, by id, asked once per chunk.</summary>
    public Dictionary<Guid, bool> Members { get; } = [];

    /// <summary>The bytes of the entries this chunk has opened, which end the chunk at the part limit.</summary>
    public long Bytes { get; set; }

    /// <summary>The handle's file store, in a scope made when the first line asks. Stops the job when this host's store cannot import any more.</summary>
    public IFileStore Store
    {
        get
        {
            _scope ??= host.Open(handle);
            return TenantImportFileHost.StoreOf(_scope.ServiceProvider) ?? throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }
    }

    public void Dispose() => _scope?.Dispose();
}

/// <summary>
/// Writes a line of the <c>StoredFile</c> source: the file's bytes and record, through this host's file store and nothing else. The
/// record is not decoded into a <c>StoredFile</c> and never staged on the chunk's session, so the archive's provider, key, address and size
/// have nowhere to go. The bytes are checked against the manifest by the store before anything is stored.
/// </summary>
/// <remarks>
/// A file the store would not accept as an upload (over its limit, empty, infected) is skipped and counted, and the job goes on. A byte
/// that is not the manifest's, or an id that is another import's, stops it. A scanner that does not answer is a retry. The file store commits
/// on a session of its own, so a chunk's commit holds the job and its cursor only, and a run killed between the two finds the file again
/// and the store answers <c>AlreadyStored</c>.
/// </remarks>
internal sealed class TenantImportFiles
{
    public const string VariantsSkipped = "filesVariantsSkipped";
    public const string WithoutBytes = "filesWithoutBytes";
    public const string Unreferenced = "filesUnreferenced";
    public const string OwnerDropped = "filesOwnerDropped";
    public const string TooLarge = "filesTooLarge";
    public const string Empty = "filesEmpty";
    public const string Infected = "filesInfected";
    public const string TypeReset = "filesTypeReset";
    public const string CannotImport = "filesCannotImport";

    /// <summary>The prefix of the entries that hold a file's bytes.</summary>
    internal const string EntryPrefix = "files/";

    /// <summary>Is this source the one whose rows are files, which the file store writes? Its chunks are bounded by the entries they open.</summary>
    public static bool IsFiles(TenantRowSource source) =>
        string.Equals(source.Name, CoreTenantImportPolicies.StoredFileSource, StringComparison.Ordinal);

    /// <summary>The entries of the manifest that hold file bytes, by path. A repeated path was refused by the plan.</summary>
    public static Dictionary<string, TenantImportManifest.Entry> EntriesOf(TenantImportManifest manifest)
    {
        var entries = new Dictionary<string, TenantImportManifest.Entry>(StringComparer.Ordinal);
        foreach (var entry in manifest.Entries.Where(e => e.Path is not null && e.Path.StartsWith(EntryPrefix, StringComparison.Ordinal)))
        {
            entries.TryAdd(entry.Path!, entry);
        }

        return entries;
    }

    public async ValueTask<TenantImportLineResult> WriteAsync(TenantImportLine line, CancellationToken ct)
    {
        if (line.Policy.Kind != TenantImportKind.Import || line.Chunk?.Files is not { } chunk)
        {
            throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }

        TenantImportRowShape.Check(line.Json.Span);
        var file = TenantImportFileLine.Read(line.Json.Span);
        if (file.ParentFileId is not null)
        {
            // A cached resize has no bytes in the archive and is made again on demand.
            Count(line, VariantsSkipped, 1);
            return TenantImportLineResult.Written;
        }

        if (!chunk.Ids.Add(file.Id))
        {
            throw new TenantImportStopException(TenantImportMessages.DuplicateRow);
        }

        // The name is built from the parsed id, never from a name in the line.
        var path = $"{EntryPrefix}{file.Id:D}";
        if (!chunk.Entries.TryGetValue(path, out var entry) || entry.Bytes is not { } bytes || entry.Sha256 is not { } sha)
        {
            Count(line, WithoutBytes, 1);
            return TenantImportLineResult.Written;
        }

        var owner = await OwnerAsync(line, chunk, file, ct);
        chunk.Bytes += bytes;
        FileImportResult result;
        try
        {
            result = await ImportAsync(chunk, file, (path, bytes, sha), owner, ct);
        }
        catch (NotSupportedException)
        {
            // A store that says it imports and does not: the file is skipped and counted, and the job goes on.
            Count(line, CannotImport, 1);
            return TenantImportLineResult.Written;
        }

        Map(line, result);
        return TenantImportLineResult.Written;
    }

    /// <summary>
    /// The uploader the file keeps: the id when the handle holds a membership for it (any status), else nobody. An archive cannot make an
    /// account that is not a member of the handle the owner of a private file.
    /// </summary>
    private static async Task<Guid> OwnerAsync(TenantImportLine line, TenantImportFileChunk chunk, TenantImportFileLine file, CancellationToken ct)
    {
        var uploader = file.UploadedBy;
        if (uploader == Guid.Empty)
        {
            return Guid.Empty;
        }

        if (!chunk.Members.TryGetValue(uploader, out var member))
        {
            member = await line.Session.Query<Membership>().AnyAsync(m => m.UserId == uploader && m.TenantSlug == line.Handle, ct);
            chunk.Members[uploader] = member;
        }

        if (!member)
        {
            Count(line, OwnerDropped, 1);
        }

        return member ? uploader : Guid.Empty;
    }

    /// <summary>
    /// Hands the entry to the file store through a stream bounded to the manifest's size plus one byte. The run's token is the only limit on
    /// the read: the entry is a part of a local file, a chunk holds at most the part limit of them, and the run's slice and lease bound the rest.
    /// </summary>
    private static async Task<FileImportResult> ImportAsync(
        TenantImportFileChunk chunk, TenantImportFileLine file, (string Path, long Bytes, string Sha256) entry, Guid owner, CancellationToken ct)
    {
        var store = chunk.Store;
        await using var content = TenantImportEntryOpener.Open(chunk.Zip, entry.Path, entry.Bytes);
        return await store.ImportAsync(new FileToImport
        {
            Id = file.Id,
            Content = content,
            FileName = file.FileName,
            ContentType = file.ContentType,
            IsPublic = file.IsPublic,
            Alt = file.Alt,
            Caption = file.Caption,
            Owner = owner,
            CreatedAt = file.CreatedAt,
            ExpectedBytes = entry.Bytes,
            ExpectedSha256 = entry.Sha256,
        }, ct);
    }

    /// <summary>What the store's answer means for the job. The skips are counted. The others stop the job or ask for a retry, with fixed sentences.</summary>
    private static void Map(TenantImportLine line, FileImportResult result)
    {
        switch (result.Outcome)
        {
            case FileImportOutcome.Stored or FileImportOutcome.AlreadyStored:
                Count(line, TypeReset, result.TypeReset ? 1 : 0);
                break;
            case FileImportOutcome.SkippedTooLarge:
                Count(line, TooLarge, 1);
                break;
            case FileImportOutcome.SkippedEmpty:
                Count(line, Empty, 1);
                break;
            case FileImportOutcome.SkippedInfected:
                Count(line, Infected, 1);
                break;
            case FileImportOutcome.Changed:
                throw new TenantImportStopException(TenantImportMessages.Changed);
            case FileImportOutcome.Conflict:
                throw new TenantImportStopException(TenantImportMessages.DuplicateRow);
            case FileImportOutcome.ScannerUnavailable:
                // Never a pass: the same line is read again, from the stored cursor.
                throw new TenantImportRetryException();
            default:
                throw new TenantImportStopException(TenantImportMessages.NotAccepted);
        }
    }

    /// <summary>
    /// Counts the entries no row named, when the source's last part is closed: the file entries of the manifest less the rows that found
    /// one. A row that is a variant or has no entry found none. A repeated id inside one chunk stops the job, so the count cannot go below zero by one.
    /// </summary>
    public static void CountUnreferenced(IDictionary<string, long> warnings, long entries, long rows)
    {
        warnings.TryGetValue(VariantsSkipped, out var variants);
        warnings.TryGetValue(WithoutBytes, out var without);
        var left = entries - Math.Max(0, rows - variants - without);
        if (left > 0)
        {
            warnings[Unreferenced] = (warnings.TryGetValue(Unreferenced, out var held) ? held : 0) + left;
        }
    }

    private static void Count(TenantImportLine line, string name, long by)
    {
        if (by > 0)
        {
            line.Warnings[name] = (line.Warnings.TryGetValue(name, out var held) ? held : 0) + by;
        }
    }
}
