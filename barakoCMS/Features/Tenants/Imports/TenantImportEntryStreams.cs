using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Events;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Envelope;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Configuration;
using ContentDoc = barakoCMS.Models.Content;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>What the lines of one chunk share, so a type is looked up once per chunk and no two tokens of the chunk are equal.</summary>
internal sealed class TenantImportChunk
{
    /// <summary>The token fields of each content type seen in the chunk, or null for a type with no definition. Types are matched ignoring case, as the writer matches them.</summary>
    public Dictionary<string, IReadOnlyList<FieldDefinition>?> TokenFields { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> Issued { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether entries of a type get a stream, by type, asked once per chunk.</summary>
    public Dictionary<string, bool> Streamed { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the member lines of the chunk share.</summary>
    public TenantImportMemberChunk Members { get; } = new();

    /// <summary>What the file lines of the chunk share. Null for a chunk of any other source.</summary>
    public TenantImportFileChunk? Files { get; set; }
}

/// <summary>
/// What an import adds to an entry beyond its row: new values for its token fields, and an event stream whose fold is the row.
/// </summary>
/// <remarks>
/// The archive holds no history, and the document an entry is served from is the row, so the stream is the smallest one that
/// keeps the entry a normal one: it can be updated and rolled back through the API, the history route lists it, and a type that
/// is event sourced can be rebuilt from it. Every event carries <see cref="ImportedEvents.Header"/>, so no consumer of events
/// takes it for a change, and the origin headers the writer gives its events, when this host numbers its events.
/// </remarks>
internal sealed class TenantImportEntryStreams(IDocumentStore store, TimeProvider clock, IConfiguration? configuration = null)
{
    /// <summary>
    /// How many times the bytes of an entry's line count against the chunk's byte bound. An entry holds its data in the row and in
    /// up to three events (created, updated, a recount), and each is serialized and sent, so a chunk of entries is held in memory
    /// about this many times over what its lines weigh.
    /// </summary>
    public const int EventWeight = 4;

    /// <summary>Is this source the one whose rows are entries, which get events? Its chunks are bounded by <see cref="IsFull"/>.</summary>
    public static bool IsEntries(TenantRowSource source) => source.DocumentType == typeof(ContentDoc);

    /// <summary>Is a chunk full at <paramref name="bytes"/> of lines read, against the byte bound <paramref name="limit"/>?</summary>
    public static bool IsFull(bool entries, long bytes, long limit) => bytes * (entries ? EventWeight : 1) >= limit;

    /// <summary>The job warning that counts entries whose type has no definition on the target, which are written as stored.</summary>
    public const string WithoutType = "entriesWithoutType";

    /// <summary>The name of the transition that puts an imported entry in the lifecycle state it had.</summary>
    public const string TransitionName = "imported";

    private readonly OriginSequence _origin = new(new GaplessNumberAllocator(clock));

    /// <summary>The setting the content writer reads to decide whether a type that is not event sourced writes a stream.</summary>
    private readonly bool _documentTypesAppend = configuration?.GetValue(ContentWriter.DocumentTypesAppendKey, true) ?? true;

    /// <summary>
    /// Gives the entry new tokens and starts its stream on the chunk's session. The row itself is staged by the caller, after this,
    /// so it holds the new tokens.
    /// </summary>
    public async ValueTask StageAsync(TenantImportLine line, ContentDoc entry, CancellationToken ct)
    {
        // A date that is not there reads as unstated to the fold, which takes the time of the write instead, so no list of events
        // can fold to such a row.
        if (entry.CreatedAt == default || entry.UpdatedAt == default)
        {
            throw new TenantImportStopException(TenantImportMessages.BadRow);
        }

        entry.Data ??= [];
        await IssueTokensAsync(line, entry, ct);

        // As the content writer decides it: an event sourced type always has a stream, any other type only when the deployment
        // appends for every type. A stream no later write would append to would show a history that stops at the import.
        if (!await StreamsAsync(line, entry.ContentType, ct))
        {
            return;
        }

        var stream = line.Session.Events.StartStream<ContentDoc>(entry.Id, EventsFor(entry).ToArray());
        var node = EventEnvelopeContext.NodeOf(store);
        foreach (var @event in stream.Events)
        {
            @event.SetHeader(ImportedEvents.Header, line.JobId.ToString());
            if (entry.BranchId is { } branch)
            {
                @event.SetHeader(EnvelopeHeaders.BranchId, branch.ToString());
            }

            if (node != Guid.Empty)
            {
                await _origin.StampAsync(line.Session, node, @event, ct);
            }
        }
    }

    private async ValueTask<bool> StreamsAsync(TenantImportLine line, string? type, CancellationToken ct)
    {
        if (_documentTypesAppend)
        {
            return true;
        }

        var chunk = line.Chunk ?? new TenantImportChunk();
        var key = type ?? string.Empty;
        if (!chunk.Streamed.TryGetValue(key, out var streamed))
        {
            streamed = key.Length > 0
                && await new ContentSourcingPolicyService(line.Session).IsEventSourcedAsync(key, ct);
            chunk.Streamed[key] = streamed;
        }

        return streamed;
    }

    /// <summary>
    /// A new value for each token field of the entry's type, whatever the file carried there: the export took the old ones out,
    /// and a file that has one is not trusted with it. Rollup and computed values stay as stored. An entry whose type has no
    /// definition on the target is left as it is and counted.
    /// </summary>
    private static async ValueTask IssueTokensAsync(TenantImportLine line, ContentDoc entry, CancellationToken ct)
    {
        var chunk = line.Chunk ?? new TenantImportChunk();
        var type = entry.ContentType ?? string.Empty;
        if (!chunk.TokenFields.TryGetValue(type, out var fields))
        {
            var definition = type.Length == 0 ? null : await AccountContentTypes.ResolveAsync(line.Session, type, ct);
            fields = definition is null
                ? null
                : [.. (definition.Fields ?? []).Where(f => f is not null && TokenFields.IsToken(f.Type))];
            chunk.TokenFields[type] = fields;
        }

        if (fields is null)
        {
            line.Warnings[WithoutType] = (line.Warnings.TryGetValue(WithoutType, out var held) ? held : 0) + 1;
            return;
        }

        foreach (var field in fields)
        {
            ContentTokenIssuer.RemoveKeys(entry.Data, field.Name);
            entry.Data[field.Name] = ContentTokenIssuer.NewToken(field, chunk.Issued);
        }
    }

    /// <summary>
    /// The smallest list of events whose fold (<c>ContentProjection.Fold</c>) is <paramref name="row"/> on every field the fold
    /// sets. <c>ContentCreated</c> takes the type, data, status, sensitivity, search text, creator and the created time. Then
    /// only what the row needs: a scheduled publish or unpublish, a scheduled sensitivity change, the lifecycle state, and one
    /// <c>ContentUpdated</c> when the updated time or the last modifier still differs. The last of those carries the row's
    /// updated time and last modifier, because each one sets both. A recount time is a <c>ContentFieldChanged</c>, which sets
    /// neither.
    /// </summary>
    internal static IReadOnlyList<object> EventsFor(ContentDoc row)
    {
        var id = row.Id;
        var events = new List<object>
        {
            new ContentCreated(id, row.ContentType, row.Data, row.Status, row.CreatedBy, row.SearchText, row.Sensitivity, row.CreatedAt),
        };

        var steps = new List<Func<DateTime, Guid, object>>();
        if (row.ScheduledPublishAt is not null || row.ScheduledUnpublishAt is not null)
        {
            steps.Add((at, by) => new ContentScheduled(id, row.ScheduledPublishAt, row.ScheduledUnpublishAt, by, at));
        }

        if (row.ScheduledSensitivity is not null || row.ScheduledSensitivityAt is not null)
        {
            steps.Add((at, by) => new ContentSensitivityScheduled(id, row.ScheduledSensitivity, row.ScheduledSensitivityAt, by, at));
        }

        if (row.LifecycleState is { } state)
        {
            steps.Add((at, by) => new ContentTransitioned(id, TransitionName, string.Empty, state, by, at));
        }

        if (steps.Count == 0 && (row.UpdatedAt != row.CreatedAt || row.LastModifiedBy != row.CreatedBy))
        {
            steps.Add((at, by) => new ContentUpdated(id, row.Data, by, row.SearchText, at));
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var last = i == steps.Count - 1;
            events.Add(steps[i](last ? row.UpdatedAt : row.CreatedAt, last ? row.LastModifiedBy : row.CreatedBy));
        }

        if (row.RollupsAt is { } recounted)
        {
            events.Add(new ContentFieldChanged(id, "rollups", row.Data, row.SearchText, row.LastModifiedBy, row.UpdatedAt) { RollupsAt = recounted });
        }

        return events;
    }
}
