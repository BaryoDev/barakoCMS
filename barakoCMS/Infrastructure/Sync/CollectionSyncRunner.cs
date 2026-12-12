using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Sync;

/// <summary>
/// What one run of a collection sync did. Excluded counts items an exclude rule skipped, which
/// unlike Skipped is not a fault. Archived counts entries archived because the run no longer
/// produced them.
/// </summary>
internal sealed record CollectionSyncOutcome(
    bool Succeeded, int Created, int Updated, int Unchanged, int Skipped, string? Error, int Excluded = 0)
{
    public static CollectionSyncOutcome Failed(string error) => new(false, 0, 0, 0, 0, error);

    public int Archived { get; init; }

    /// <summary>The keys of the entries this run created, updated or left unchanged.</summary>
    public IReadOnlySet<string> Produced { get; init; } = new HashSet<string>();

    /// <summary>
    /// Whether the run read everything the source holds: at least one item, no <c>MaxEntries</c>
    /// cut, no next page, and no item skipped, whose key would be unknown. An empty answer counts as
    /// incomplete, since a provider having a bad moment answers with an empty list too.
    /// </summary>
    public bool ReadAll { get; init; }

    /// <summary>Entries this run left standing, whether or not it had to write them.</summary>
    public int Entries => Created + Updated + Unchanged;
}

internal interface ICollectionSyncRunner
{
    /// <summary>
    /// Fetches the source, writes the entries, and records the outcome on the sync itself.
    /// </summary>
    /// <remarks>
    /// The session comes from the scope this is resolved in, so the caller decides which tenant is
    /// being filled by choosing the scope. A sweep opens one per partition.
    /// </remarks>
    Task<CollectionSyncOutcome> RunAsync(CollectionSync sync, CancellationToken ct);
}

/// <summary>
/// Fills a content type's entries from an outside source, once.
/// </summary>
/// <remarks>
/// The outbound half of this is entirely the existing connector path: a request definition composed
/// by <see cref="IRequestComposer"/> and sent by <see cref="IConnectorFetcher"/>, which is the same
/// class, the same HTTP client, the same address guard and the same credential handling that a
/// workflow's Request action uses. Nothing here opens a socket of its own.
///
/// The inbound half writes ordinary <see cref="Content"/> through <see cref="IContentWriter"/>, so a
/// synced entry has a stream, a history and a workflow trigger exactly like an entry somebody typed.
/// </remarks>
internal sealed class CollectionSyncRunner(
    IDocumentSession session,
    IRequestComposer composer,
    IConnectorFetcher fetcher,
    IContentWriter writer,
    IContentLifecycleRunner lifecycle,
    ILogger<CollectionSyncRunner> logger) : ICollectionSyncRunner
{
    /// <summary>The largest response body a sync will read.</summary>
    /// <remarks>
    /// Two megabytes is several times the largest of the sources this was written for (a NuGet
    /// search page, a GitHub releases page, a blog feed) and small enough that a provider answering
    /// something unbounded cannot be the reason the sweep runs out of memory.
    /// </remarks>
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    /// <summary>The actor a synced write is attributed to. Not a user, because no user did it.</summary>
    public static readonly Guid SystemActor = Guid.Empty;

    public async Task<CollectionSyncOutcome> RunAsync(CollectionSync sync, CancellationToken ct)
    {
        var outcome = await ApplyAsync(sync, ct);

        if (outcome.Succeeded && sync.ArchiveMissing)
        {
            outcome = outcome with { Archived = await ArchiveMissingAsync(sync, outcome.Produced, outcome.ReadAll, ct) };
        }

        sync.LastRunAt = DateTime.UtcNow;
        sync.UpdatedAt = sync.LastRunAt.Value;

        if (outcome.Succeeded)
        {
            sync.LastSuccessAt = sync.LastRunAt;
            sync.LastEntryCount = outcome.Entries;
            sync.LastError = null;
            sync.ConsecutiveFailures = 0;
        }
        else
        {
            // The entries are not touched, and LastSuccessAt and LastEntryCount are left where the
            // last good run put them. That pair is what tells an operator the page they are looking
            // at is real but stale, rather than empty.
            sync.LastError = outcome.Error;
            sync.ConsecutiveFailures++;

            logger.LogWarning(
                "Collection sync {Slug} failed ({Failures} in a row): {Reason}",
                sync.Slug, sync.ConsecutiveFailures, outcome.Error);
        }

        session.Store(sync);
        await session.SaveChangesAsync(ct);

        return outcome;
    }

    /// <summary>
    /// Archives the published entries this sync owns that a complete run did not produce, and
    /// records what it owns now.
    /// </summary>
    /// <returns>How many entries were archived.</returns>
    /// <remarks>
    /// A run that is not complete archives nothing and only adds to what the sync owns: an item it
    /// did not read may still be at the source. A skipped item counts as incomplete too, since its
    /// key is unknown and its entry would otherwise look missing.
    ///
    /// Nothing is saved here. The archives are staged and committed with the sync document by
    /// <see cref="RunAsync"/>, so an entry is never archived without its key reaching
    /// <see cref="CollectionSync.ArchivedKeys"/>, which is what lets it be published again.
    ///
    /// Archived rather than erased, through the same ContentStatusChanged the status endpoint and the
    /// schedule append, so history and workflows see it. Only a Published entry is archived: a draft
    /// or an entry somebody already archived is left as it is.
    /// </remarks>
    private async Task<int> ArchiveMissingAsync(
        CollectionSync sync, IReadOnlySet<string> produced, bool complete, CancellationToken ct)
    {
        var archivedKeys = sync.ArchivedKeys.Where(k => !produced.Contains(k)).ToList();

        if (!complete)
        {
            sync.SyncedKeys = sync.SyncedKeys
                .Where(k => !produced.Contains(k))
                .Concat(produced.Order(StringComparer.Ordinal))
                .TakeLast(CollectionSync.MaxSyncedKeys)
                .ToList();
            sync.ArchivedKeys = archivedKeys;
            return 0;
        }

        var archived = 0;

        foreach (var key in sync.SyncedKeys.Where(k => !produced.Contains(k)))
        {
            var entry = await session.LoadAsync<Content>(EntryId(sync.ContentType, key), ct);
            if (entry is not { Status: ContentStatus.Published }) continue;

            await writer.AppendAsync(
                entry, new ContentStatusChanged(entry.Id, ContentStatus.Archived, SystemActor, DateTime.UtcNow), ct);

            archivedKeys.Add(key);
            archived++;
        }

        sync.SyncedKeys = produced.Order(StringComparer.Ordinal).ToList();
        sync.ArchivedKeys = archivedKeys.TakeLast(CollectionSync.MaxArchivedKeys).ToList();

        return archived;
    }

    private async Task<CollectionSyncOutcome> ApplyAsync(CollectionSync sync, CancellationToken ct)
    {
        // Looked at before the fetch so a run that cannot write does not ask the provider. Each row
        // checks again under the type lock, which is the check that counts.
        if (await FieldChanges.RunningAsync(session, sync.ContentType, ct) is { } running)
        {
            return CollectionSyncOutcome.Failed(FieldChanges.WritesWait(running));
        }

        if (await session.Query<ContentTypeDefinition>().FirstNamedAsync(sync.ContentType, ct) is null)
        {
            return CollectionSyncOutcome.Failed(TypeGone(sync));
        }

        var fetched = await FetchAsync(sync, ct);
        if (fetched.Error is not null)
        {
            return CollectionSyncOutcome.Failed(fetched.Error);
        }

        var payload = sync.Source == SyncSource.Feed
            ? SyncPayloadReader.ReadFeed(fetched.Body!, sync.MaxEntries)
            : SyncPayloadReader.ReadJson(fetched.Body!, sync.ItemsPath, sync.MaxEntries, MappedPaths(sync), sync.IncompleteWhen);

        if (!payload.Ok)
        {
            return CollectionSyncOutcome.Failed(payload.Error!);
        }

        var tally = new RunTally();

        foreach (var row in payload.Rows)
        {
            ct.ThrowIfCancellationRequested();

            var result = await ApplyRowAsync(sync, row, ct);
            if (result.Kind == RowKind.Stopped)
            {
                return CollectionSyncOutcome.Failed(result.Reason!);
            }

            tally.Add(result);
        }

        if (tally.Created + tally.Updated + tally.Unchanged == 0 && tally.Skipped > 0)
        {
            // Every item was unusable, which is a broken mapping rather than a quiet run. Reported
            // as a failure so it shows up where an operator looks, and so the entries from the last
            // good run are what the site keeps serving.
            return CollectionSyncOutcome.Failed(
                $"None of the {tally.Skipped} item(s) in the response could be mapped: {tally.FirstSkip}.");
        }

        // Every row lands in exactly one of the other four, so the rest were excluded.
        var excluded = payload.Rows.Count - tally.Created - tally.Updated - tally.Unchanged - tally.Skipped;

        return new CollectionSyncOutcome(true, tally.Created, tally.Updated, tally.Unchanged, tally.Skipped, null, excluded)
        {
            Produced = tally.Produced,
            ReadAll = (payload.Rows.Count > 0 || (sync.EmptyIsComplete && !payload.MarkerMissing)) && !payload.Truncated && !fetched.HasNextPage && tally.Skipped == 0,
        };
    }

    private const string LockUnavailable =
        "The type's lock could not be taken, so the run stopped there. It runs again when it is next due.";

    private static string TypeGone(CollectionSync sync) =>
        $"Content type '{sync.ContentType}' no longer exists, so there is nowhere to write entries.";

    private enum RowKind { Excluded, Skipped, Unchanged, Created, Updated, Stopped }

    /// <summary>What one row did. The key is set when the row counts as produced, whether or not it was written.</summary>
    private readonly record struct RowResult(RowKind Kind, string? Key = null, string? Reason = null);

    private sealed class RunTally
    {
        public int Created { get; private set; }
        public int Updated { get; private set; }
        public int Unchanged { get; private set; }
        public int Skipped { get; private set; }
        public string? FirstSkip { get; private set; }
        public HashSet<string> Produced { get; } = new(StringComparer.Ordinal);

        public void Add(RowResult result)
        {
            if (result.Key is not null) Produced.Add(result.Key);

            switch (result.Kind)
            {
                case RowKind.Created: Created++; break;
                case RowKind.Updated: Updated++; break;
                case RowKind.Unchanged: Unchanged++; break;
                case RowKind.Skipped:
                    Skipped++;
                    FirstSkip ??= result.Reason;
                    break;
            }
        }
    }

    /// <summary>
    /// One row, from the type's lock to the commit. The lock is taken per row, shared, and the type
    /// is read after it, so the row is mapped with the type that holds when it is written.
    /// </summary>
    /// <remarks>
    /// A field change takes the same lock exclusive when it starts, so it waits for the row in
    /// flight and the next row waits for it. Once a change is running the writer refuses entry
    /// writes to the type, so the row stops the run and the sync records why, as a failed run does.
    /// The entries are left as they are and the sync runs again when it is next due.
    /// </remarks>
    private async Task<RowResult> ApplyRowAsync(CollectionSync sync, IReadOnlyDictionary<string, string> row, CancellationToken ct)
    {
        // The rules are checked when a sync is saved, but a stored sync can predate a check, and
        // a failure here must still reach LastRunAt and LastError rather than leave it due.
        try
        {
            if (SyncRules.Excluded(sync.Exclude, row)) return new RowResult(RowKind.Excluded);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RuleFailure(sync, ex);
        }

        TypeSharedLock lockTaken;
        try
        {
            lockTaken = await TypeSharedLock.TakeAsync(session.DocumentStore, session.TenantId, sync.ContentType, logger, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A timeout or no connection to give. The reason stays in the log: what is recorded on the
            // sync is shown to the people who manage it.
            logger.LogWarning(ex, "Collection sync {Slug} could not take the lock on '{ContentType}'", sync.Slug, sync.ContentType);
            return new RowResult(RowKind.Stopped, Reason: LockUnavailable);
        }

        await using var held = lockTaken;

        if (await FieldChanges.RunningAsync(session, sync.ContentType, ct) is { } running)
        {
            return new RowResult(RowKind.Stopped, Reason: FieldChanges.WritesWait(running));
        }

        var schema = await session.Query<ContentTypeDefinition>().FirstNamedAsync(sync.ContentType, ct);
        if (schema is null)
        {
            return new RowResult(RowKind.Stopped, Reason: TypeGone(sync));
        }

        Dictionary<string, object>? mapped;
        string? key, reason;

        try
        {
            mapped = Map(sync, schema, row, out key, out reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return RuleFailure(sync, ex);
        }

        return mapped is null || string.IsNullOrWhiteSpace(key)
            ? new RowResult(RowKind.Skipped, Reason: reason)
            : await WriteRowAsync(sync, schema, key, mapped, ct);
    }

    private RowResult RuleFailure(CollectionSync sync, Exception ex)
    {
        logger.LogError(ex, "Collection sync {Slug} could not apply its rules to an item", sync.Slug);
        return new RowResult(
            RowKind.Stopped,
            Reason: $"A field rule or exclude rule failed on an item ({ex.GetType().Name}), so the run stopped there.");
    }

    /// <summary>Creates the entry, or updates it with the mapped fields, and saves. Runs under the type lock.</summary>
    private async Task<RowResult> WriteRowAsync(
        CollectionSync sync, ContentTypeDefinition schema, string key, Dictionary<string, object> mapped, CancellationToken ct)
    {
        var id = EntryId(sync.ContentType, key);
        var existing = await session.LoadAsync<Content>(id, ct);

        if (existing is null)
        {
            await CreateEntryAsync(sync, schema, id, mapped, ct);
            return new RowResult(RowKind.Created, key);
        }

        var merged = Merged(sync, existing.Data, mapped);
        var changed = Changed(existing.Data, merged);
        var restore = sync.ArchiveMissing
            && existing.Status == ContentStatus.Archived
            && sync.ArchivedKeys.Contains(key, StringComparer.Ordinal);

        if (!changed && !restore)
        {
            return new RowResult(RowKind.Unchanged, key);
        }

        // The entry's number is written once, on create. A source row that sends a different one
        // is skipped, as an update with one is refused.
        if (changed && ContentValidatorService.KeepStoredNumber(schema, merged, existing, refuseDifferent: true) is { } numbered)
        {
            return new RowResult(RowKind.Skipped, key, numbered);
        }

        if (changed && await RefusalAsync(sync.ContentType, id, merged, existing.Data, ct) is { } refusal)
        {
            session.EjectAllPendingChanges(); // drop what this row's hooks staged, or the next save commits it
            return new RowResult(RowKind.Skipped, key, refusal);
        }

        if (changed)
        {
            await writer.AppendAsync(
                existing,
                new ContentUpdated(id, merged, SystemActor, SearchText(merged, schema), DateTime.UtcNow),
                ct);
        }

        if (restore)
        {
            await writer.AppendAsync(
                existing, new ContentStatusChanged(id, sync.EntryStatus, SystemActor, DateTime.UtcNow), ct);
        }

        await session.SaveChangesAsync(ct);
        return new RowResult(RowKind.Updated, key);
    }

    private async Task CreateEntryAsync(
        CollectionSync sync, ContentTypeDefinition schema, Guid id, Dictionary<string, object> mapped, CancellationToken ct)
    {
        // A field the mapping leaves out takes its default, as on any other create. Only a new
        // entry: an update keeps what is stored.
        barakoCMS.Core.Validation.FieldDefaults.Apply(schema.Fields, mapped);

        await writer.CreateAsync(
            new ContentCreated(
                id, sync.ContentType, mapped, sync.EntryStatus, SystemActor,
                SearchText(mapped, schema), SensitivityLevel.Public, DateTime.UtcNow),
            ct);

        await session.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The stored entry with the mapped fields written over it. Started from what is stored, so a
    /// field an editor filled in by hand and the mapping does not name survives the next sync.
    /// </summary>
    private static Dictionary<string, object> Merged(
        CollectionSync sync, Dictionary<string, object> stored, Dictionary<string, object> mapped)
    {
        var merged = new Dictionary<string, object>(stored, StringComparer.Ordinal);
        foreach (var (field, value) in mapped)
        {
            merged[field] = Floor(sync, field, stored, value);
        }

        return merged;
    }

    /// <summary>
    /// Runs the same hooks an edit by hand goes through, so a rule a type keeps (a posted entry that
    /// may not change, say) holds for a sync too. Returns why they refused the row, or null.
    /// </summary>
    private async Task<string?> RefusalAsync(
        string contentType, Guid id, Dictionary<string, object> merged, Dictionary<string, object> stored, CancellationToken ct)
    {
        var refused = await lifecycle.RunBeforeSaveAsync(contentType, id, merged, stored, SystemActor, ct);
        return refused.Count > 0 ? string.Join(" ", refused) : null;
    }

    private async Task<(string? Body, string? Error, bool HasNextPage)> FetchAsync(CollectionSync sync, CancellationToken ct)
    {
        if (sync.Source == SyncSource.Feed)
        {
            if (!Uri.TryCreate(sync.FeedUrl, UriKind.Absolute, out var feed)
                || (feed.Scheme != Uri.UriSchemeHttp && feed.Scheme != Uri.UriSchemeHttps))
            {
                return (null, "The feed URL is not an absolute http or https URL.", false);
            }

            var feedResult = await fetcher.FetchAsync(
                connector: null,
                new ComposedRequest("GET", feed.AbsoluteUri, new Dictionary<string, string>(), null, null),
                MaxResponseBytes, ct);

            return feedResult.Succeeded
                ? (feedResult.Body, null, feedResult.HasNextPage)
                : (null, Describe(feedResult), false);
        }

        var definition = await session.Query<RequestDefinition>().Live()
            .FirstOrDefaultAsync(r => r.Slug == sync.RequestSlug, ct);

        if (definition is null)
        {
            return (null, $"No request definition with the slug '{sync.RequestSlug}'.", false);
        }

        var connector = await session.Query<Connector>().Live()
            .FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);

        if (connector is null)
        {
            return (null,
                $"Request '{definition.Slug}' names connector '{definition.ConnectorSlug}', which does not exist.", false);
        }

        if (!connector.Enabled)
        {
            return (null, $"Connector '{connector.Slug}' is disabled.", false);
        }

        // Composed against an empty entry of the target type. A sync request's templates address the
        // source rather than an entry, so there is nothing for a {{field}} hole to resolve against,
        // and passing the type means the composer's refusal of a Sensitive field still runs.
        var composed = await composer.ComposeAsync(
            definition,
            connector,
            new Content { ContentType = sync.ContentType },
            idempotencyKey: null,
            ct);

        if (!composed.Ok)
        {
            return (null, composed.Refusal, false);
        }

        var result = await fetcher.FetchAsync(connector, composed, MaxResponseBytes, ct);

        return result.Succeeded ? (result.Body, null, result.HasNextPage) : (null, Describe(result), false);
    }

    private static string Describe(ConnectorFetchResult result) =>
        result.Error ?? (result.StatusCode is { } code ? $"The provider answered {code}." : "The fetch failed.");

    /// <summary>
    /// The mapped fields of one item, or null with the reason it cannot be an entry.
    /// </summary>
    /// <remarks>
    /// A missing source value is not a reason. A feed entry with no category, or a package with no
    /// description, is ordinary, and dropping the whole item over it would mean one incomplete row
    /// emptying a page. Only the key is required, and a value that cannot be converted to the
    /// field's declared type fails the item, because storing "n/a" in an int field produces an entry
    /// the validator would have refused from anybody else.
    /// </remarks>
    private static Dictionary<string, object>? Map(
        CollectionSync sync,
        ContentTypeDefinition schema,
        IReadOnlyDictionary<string, string> row,
        out string? key,
        out string? reason)
    {
        reason = null;
        key = null;
        var mapped = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var (field, path) in sync.FieldMap)
        {
            var definition = schema.Fields.FirstOrDefault(
                f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));

            // The save-time validator refuses a mapping onto a field the type does not have, so this
            // is a field removed from the type after the sync was configured. Skipped rather than
            // written, since writing it would put a key in the bag that no schema describes.
            if (definition is null) continue;

            if (barakoCMS.Core.Validation.ReferenceFields.IsMultiple(definition))
            {
                reason = $"'{field}' holds a list of references, which a sync does not fill";
                return null;
            }

            if (!row.TryGetValue(path, out var text) || text.Length == 0) continue;

            if (!TryConvert(text, definition.Type, out var value))
            {
                reason = $"'{path}' does not convert to the {definition.Type} field '{field}'";
                return null;
            }

            if (barakoCMS.Core.Validation.MoneyFields.ValueError(definition, value!) is not null)
            {
                reason = $"'{path}' has more decimal places than the money field '{field}' takes";
                return null;
            }

            mapped[definition.Name] = value!;

            if (string.Equals(field, sync.KeyField, StringComparison.OrdinalIgnoreCase))
            {
                key = text;
            }
        }

        foreach (var (field, rule) in sync.FieldRules)
        {
            var definition = schema.Fields.FirstOrDefault(
                f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));

            if (definition is null) continue;

            if (barakoCMS.Core.Validation.ReferenceFields.IsMultiple(definition))
            {
                reason = $"'{field}' holds a list of references, which a sync does not fill";
                return null;
            }

            switch (SyncRules.Evaluate(rule, row))
            {
                case List<string> list when string.Equals(definition.Type, "array", StringComparison.OrdinalIgnoreCase):
                    mapped[definition.Name] = list;
                    break;

                case string text:
                    if (!TryConvert(text, definition.Type, out var value))
                    {
                        reason = $"the rule for '{field}' made a value that does not convert to the {definition.Type} field";
                        return null;
                    }

                    if (barakoCMS.Core.Validation.MoneyFields.ValueError(definition, value!) is not null)
                    {
                        reason = $"the rule for '{field}' made a value with more decimal places than the money field takes";
                        return null;
                    }

                    mapped[definition.Name] = value!;

                    if (string.Equals(field, sync.KeyField, StringComparison.OrdinalIgnoreCase))
                    {
                        key = text;
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(key))
        {
            reason ??= $"an item has no value for the key field '{sync.KeyField}'";
            return null;
        }

        return mapped;
    }

    private static bool TryConvert(string text, string fieldType, out object? value)
    {
        // Only the spelling "int" converts. A field declared "integer" or "number" keeps the cell
        // text, as it always has: converting it would skip items that sync today and turn stored
        // text into numbers, which fires an update on every entry (#706).
        switch (fieldType.ToLowerInvariant())
        {
            case "int":
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
                {
                    value = whole;
                    return true;
                }
                break;

            case "decimal" or "money":
                if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                {
                    value = number;
                    return true;
                }
                break;

            case "bool":
                if (bool.TryParse(text, out var flag))
                {
                    value = flag;
                    return true;
                }
                break;

            case "date" or "datetime":
                if (DateTimeOffset.TryParse(
                        text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment))
                {
                    value = moment.UtcDateTime;
                    return true;
                }
                break;

            // A sync runs for no signed-in user and its values come from another system, so it
            // fills no file field. The item is reported as one that does not convert.
            case barakoCMS.Core.Validation.FileFields.TypeName:
            case barakoCMS.Core.Validation.InlineImageFields.TypeName:
                break;

            default:
                value = text;
                return true;
        }

        value = null;
        return false;
    }

    /// <summary>
    /// The greater of the stored and the fetched value, for a field the sync declares a floor on.
    /// </summary>
    /// <remarks>
    /// A download count is what this exists for. A registry index that is lagging answers a smaller
    /// number than it did an hour ago, and writing that walks the count backwards on a page that is
    /// only ever meant to go up. The floor is opt in per field, because for a price or a stock level
    /// the smaller number is the true one.
    /// </remarks>
    private static object Floor(
        CollectionSync sync, string field, IReadOnlyDictionary<string, object> stored, object fetched)
    {
        if (!sync.FloorFields.Contains(field, StringComparer.OrdinalIgnoreCase)) return fetched;
        if (!stored.TryGetValue(field, out var current)) return fetched;

        return AsDecimal(current) is { } was && AsDecimal(fetched) is { } now && was > now ? current : fetched;
    }

    /// <summary>
    /// A stored or fetched value as a number, or null when it is not one.
    /// </summary>
    /// <remarks>
    /// A value read back out of the JSON bag arrives as whatever the serializer made of it, which
    /// for a number is a <c>JsonElement</c> or a boxed <c>long</c> depending on the path it took.
    /// Comparing those with <c>IComparable</c> across types throws, so both sides go through decimal.
    /// </remarks>
    private static decimal? AsDecimal(object? value) => value switch
    {
        null => null,
        decimal d => d,
        long l => l,
        int i => i,
        double db => (decimal)db,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } e
            => e.TryGetDecimal(out var parsed) ? parsed : null,
        string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var text) => text,
        _ => null,
    };

    /// <summary>Does the merged data differ from what is stored?</summary>
    /// <remarks>
    /// Asked before every write, and it is not an optimisation. A sync that appended a
    /// ContentUpdated for every entry on every tick would add a hundred events an hour to a hundred
    /// streams for data that did not change, fire every "Updated" workflow each time, and move every
    /// entry to the top of any recently-updated list once an hour, permanently.
    ///
    /// Compared by the text the serializer would write, because the two sides are a freshly
    /// converted value and one that has been through JSON, so <c>1200L</c> and a JsonElement holding
    /// 1200 are the same stored value spelled two ways.
    /// </remarks>
    private static bool Changed(IReadOnlyDictionary<string, object> stored, IReadOnlyDictionary<string, object> merged)
    {
        if (stored.Count != merged.Count) return true;

        foreach (var (field, value) in merged)
        {
            if (!stored.TryGetValue(field, out var current)) return true;
            if (!Same(current, value)) return true;
        }

        return false;
    }

    /// <summary>Is a stored value the same as the one about to be written?</summary>
    /// <remarks>
    /// A fetched datetime is compared as an instant. The stored one is the text the serializer
    /// wrote, "2026-09-21T10:12:29Z", and formatting the fetched one gives seven fractional digits,
    /// so compared as text they never matched and every run rewrote every entry (#987).
    /// </remarks>
    private static bool Same(object? stored, object? fresh) => fresh switch
    {
        DateTime moment => Instant(stored) == moment.ToUniversalTime(),
        System.Collections.IEnumerable items and not string and not System.Collections.IDictionary
            => Elements(stored) is { } was && was.Select(Text).SequenceEqual(items.Cast<object?>().Select(Text)),
        _ => string.Equals(Text(stored), Text(fresh), StringComparison.Ordinal),
    };

    private static DateTime? Instant(object? value) => value switch
    {
        DateTime moment => moment.ToUniversalTime(),
        DateTimeOffset moment => moment.UtcDateTime,
        string or System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String }
            when DateTimeOffset.TryParse(Text(value), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) => parsed.UtcDateTime,
        _ => null,
    };

    private static IEnumerable<object?>? Elements(object? value) => value switch
    {
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } array
            => array.EnumerateArray().Select(e => (object?)e),
        System.Collections.IEnumerable items and not string and not System.Collections.IDictionary
            => items.Cast<object?>(),
        _ => null,
    };

    private static string Text(object? value) => value switch
    {
        null => string.Empty,
        System.Text.Json.JsonElement element => element.ValueKind == System.Text.Json.JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : element.GetRawText(),
        DateTime moment => moment.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset moment => moment.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        System.Collections.IEnumerable items and not string and not System.Collections.IDictionary
            => string.Join(' ', items.Cast<object?>().Select(Text)),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>Every path the sync's mapping, rules and exclusions read.</summary>
    private static List<string> MappedPaths(CollectionSync sync) =>
        sync.FieldMap.Values
            .Concat(sync.FieldRules.Values.SelectMany(SyncRules.PathsOf))
            .Concat(sync.Exclude.Select(e => e.Path))
            .ToList();

    /// <summary>The same derived search text the create and update endpoints write.</summary>
    private static string SearchText(IReadOnlyDictionary<string, object> data, ContentTypeDefinition schema)
    {
        var publicFields = schema.Fields
            .Where(barakoCMS.Core.Validation.PublicFields.InSearchText)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return barakoCMS.Core.Validation.SearchTextBuilder.Build(data, publicFields);
    }

    /// <summary>
    /// The id an entry with this key takes, in this collection.
    /// </summary>
    /// <remarks>
    /// Derived rather than looked up, which is what makes a re-sync an update instead of a
    /// duplicate: the same key always addresses the same entry, in one load, whatever order the
    /// source answers in and however many entries the collection already holds. Querying the JSON
    /// bag for the key instead would be a scan per item per tick.
    ///
    /// Keyed on the content type rather than on the sync's slug, so renaming a sync does not orphan
    /// everything it has written. The consequence is the right one: two syncs filling the same
    /// collection with the same key are writing the same entry, and should be.
    /// </remarks>
    internal static Guid EntryId(string contentType, string key)
    {
        var digest = SHA256.HashData(
            Encoding.UTF8.GetBytes($"barakocms:collection-sync:{contentType.ToLowerInvariant()}:{key}"));

        var bytes = digest.AsSpan(0, 16).ToArray();

        // Version 8 (custom) and the RFC 4122 variant, so what is stored is a well formed UUID
        // rather than sixteen arbitrary bytes that happen to fit the column.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, bigEndian: true);
    }
}
