using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Caching;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
// RequireRateLimiting lives here; this project is not a Web SDK project, so it is not implicitly used.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BarakoCMS.AI.Features;

public sealed record SemanticHit(string ContentType, string? Slug, string Title, double Score);

public sealed record SemanticResponse(IReadOnlyList<SemanticHit> Results, int Count, string Query)
{
    /// <summary>
    /// True when only part of what matched was ranked, so a better match may exist outside that part. The
    /// in-application ranking sets it when the type holds more embeddings than
    /// <see cref="AiOptions.SemanticSearchScanLimit"/>. A <c>filter[...]</c> sets it, on either path, when
    /// more entries match than that. The database ranks every entry of the tenant and type and never sets
    /// it for a search without a filter.
    /// </summary>
    public bool Truncated { get; init; }
}

/// <summary>
/// GET /api/public/{type}/semantic?q=…&amp;limit=… — vector search over a type's index. Embeds the query,
/// ranks stored vectors by cosine similarity, then re-verifies each candidate is STILL Published and
/// document-Public before returning it — so an entry unpublished or hidden since indexing never leaks.
/// With pgvector the ranking, the tenant filter and that check are one statement in the database
/// (<see cref="VectorSql"/>), and only when <see cref="VectorSearch"/> is ready. Otherwise the stored
/// vectors are read, a bounded number, and ranked in memory as before.
/// Anonymous and cacheable; the literal "semantic" segment wins over the {slug} route. Takes the
/// delivery list's <c>filter[field][op]=value</c> parameters, applied before ranking.
/// After its embedding call a search holds a place while it reads the database. One that cannot get a place
/// within <see cref="AiOptions.SemanticSearchQueueSeconds"/> answers 429, and one whose read reaches the command
/// timeout answers 503, both with Retry-After and neither cached. The limits are off unless set.
/// </summary>
public class SemanticSearchEndpoint(
    IQuerySession session,
    IEmbeddingClient embed) : EndpointWithoutRequest<SemanticResponse>
{
    private const int MaxResults = 20;
    internal const int MaxQueryLength = 500;

    private const double Floor = 0.4; // ignore weak matches so an unrelated query returns nothing

    // A ranking that ran out of time says the database is slow, so a client is asked to wait longer than
    // for a refused place, which frees up as soon as another search finishes.
    internal const int TimeoutRetryAfterSeconds = 30;
    internal const int BusyRetryAfterSeconds = 1;
    internal const string TimeoutMessage = "The search took too long. Please try again later.";
    internal const string BusyMessage = "Too many searches are running. Please try again later.";

    public override void Configure()
    {
        Get("/api/public/{type}/semantic");
        AllowAnonymous();
        Options(x => x.WithMetadata(DeliveryCache.Validators).RequireRateLimiting(AiOptions.SemanticSearchRateLimitPolicy));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var type = Route<string>("type") ?? string.Empty;
        var q = (Query<string>("q", isRequired: false) ?? string.Empty).Trim();
        var limit = Math.Clamp(Query<int?>("limit", isRequired: false) ?? 5, 1, MaxResults);

        var empty = new SemanticResponse(Array.Empty<SemanticHit>(), 0, q);

        // Semantic search is public delivery in another form, so it answers to the same type-level
        // opt-in. Checked before anything else: embedding an unserviceable query would still spend a
        // model call, which makes an ungated endpoint a free compute endpoint as well as a leak.
        var def = await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name == type, ct);
        if (def is not { IsPubliclyDeliverable: true }) { await Send.NotFoundAsync(ct); return; }

        if (q.Length > MaxQueryLength)
        {
            AddError($"q may be at most {MaxQueryLength} characters.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        // Before the embedding call, so a refused filter costs no model call and answers 400
        // whatever q holds.
        var filter = Resolve<IPublicContentFilterParser>().Parse(HttpContext.Request.Query, def);
        if (filter.Error is not null)
        {
            AddError(filter.Error);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        if (q.Length < 2 || !embed.IsConfigured) { await Send.OkAsync(empty, ct); return; }

        // A search that would find every place taken and the queue full is refused before it spends a model
        // call. The check is advisory and may race, so a search that passes it can still be refused below after
        // its call. The call itself holds no place: it costs the embedding server, not the database, so a slow
        // one does not use up places and a search waiting on it is not refused.
        if (Resolve<SemanticRankingGate>().IsSaturated(session.TenantId))
        {
            await RefuseAsync(StatusCodes.Status429TooManyRequests, BusyRetryAfterSeconds, BusyMessage, ct);
            return;
        }

        var queryVector = await embed.EmbedAsync(q, ct);
        if (queryVector is null) { await Send.OkAsync(empty, ct); return; }

        var search = new Search(type, q, def, limit, queryVector);
        var read = await ReadAsync(search, filter, Resolve<VectorSearch>().ReadySql, ct);
        if (read.Status == ReadStatus.Busy)
        {
            await RefuseAsync(StatusCodes.Status429TooManyRequests, BusyRetryAfterSeconds, BusyMessage, ct);
            return;
        }

        if (read.Status == ReadStatus.TimedOut)
        {
            await RefuseAsync(StatusCodes.Status503ServiceUnavailable, TimeoutRetryAfterSeconds, TimeoutMessage, ct);
            return;
        }

        await RespondToReadAsync(search, read, ct);
    }

    private async Task RespondToReadAsync(Search search, Reads read, CancellationToken ct)
    {
        if (read.Matched.Ids is { Length: 0 })
        {
            SetCache(search.Type, []);
            await Send.OkAsync(new SemanticResponse(Array.Empty<SemanticHit>(), 0, search.Query), ct);
            return;
        }

        if (read.Hits is { } hits)
        {
            if (read.NeedsReindex)
            {
                AddError(
                    $"The index holds no vectors of {search.Vector.Length} dimensions for model {Resolve<IOptions<AiOptions>>().Value.EmbeddingModel} in this type. "
                    + "It was built with a different embedding model, so reindex it.");
                await Send.ErrorsAsync(409, ct);
                return;
            }

            await RespondAsync(search, hits.Select(h => (h.Id, h.Score)).ToList(), read.Matched.Truncated, ct);
            return;
        }

        // The in-memory path stays for a host with no pgvector, one older than 0.8.0, the time before the
        // table is ready, and vectors of another length than the table. It reads a bounded number of
        // rows, as #620 made it.
        await RankInMemoryAsync(search, read.Matched, read.Scanned!, ct);
    }

    private sealed record Search(string Type, string Query, ContentTypeDefinition Def, int Limit, float[] Vector);

    /// <summary>The entries a <c>filter[...]</c> matches, at most <c>scanLimit</c> of them, or null ids when there is no filter.</summary>
    private sealed record Matched(Guid[]? Ids, bool Truncated);

    private enum ReadStatus { Done, Busy, TimedOut }

    /// <summary>What the database reads of one search returned, or why there are none.</summary>
    private sealed record Reads(
        ReadStatus Status, Matched Matched, List<VectorHit>? Hits = null, bool NeedsReindex = false, List<ContentEmbedding>? Scanned = null);

    /// <summary>
    /// Every database read of a search that can scan the type, in one place and on one session: the filter id
    /// read, then the ranking and the check for a stale index, or the bounded read of the stored vectors. The
    /// place is held for these reads and for nothing else, and is given back, with the session, before the
    /// caller sends anything. The session carries the command timeout setting, and a read that reaches the
    /// command timeout ends the search with <see cref="ReadStatus.TimedOut"/>.
    /// </summary>
    private async Task<Reads> ReadAsync(Search search, IPublicContentFilter filter, VectorSql? sql, CancellationToken ct)
    {
        var options = Resolve<IOptions<AiOptions>>().Value;
        var scanLimit = Math.Clamp(options.SemanticSearchScanLimit, 1, int.MaxValue - 1);

        var place = await Resolve<SemanticRankingGate>().TryEnterAsync(session.TenantId, ct);
        if (place is null)
        {
            return new Reads(ReadStatus.Busy, new Matched(null, false));
        }

        try
        {
            // Its own session, so the command timeout applies to these reads and to nothing else: Npgsql then
            // cancels the statement in the database and keeps the connection. Disposed before the place is
            // given back.
            await using var limited = Resolve<IDocumentStore>().LightweightSession(
                new Marten.Services.SessionOptions { TenantId = session.TenantId, Timeout = options.SemanticSearchTimeoutSeconds });

            var matched = await MatchingIdsAsync(limited, search.Type, filter, scanLimit, ct);
            if (matched.Ids is { Length: 0 })
            {
                return new Reads(ReadStatus.Done, matched);
            }

            // Only a query the table can hold goes to the database. A host whose model makes vectors of another
            // length than Modules:AI:EmbeddingDimensions keeps ranking the stored documents in memory.
            if (sql is not null && search.Vector.Length == sql.Dimensions && VectorQuery.IsUsable(search.Vector))
            {
                var hits = await VectorQuery.RankAsync(
                    limited, sql, search.Type, options.EmbeddingModel, search.Vector, search.Limit, matched.Ids, ct);
                var stale = hits.Count == 0
                    && await VectorQuery.NeedsReindexAsync(limited, sql, search.Type, options.EmbeddingModel, ct);
                return new Reads(ReadStatus.Done, matched, hits, stale);
            }

            return new Reads(ReadStatus.Done, matched, Scanned: await ReadEmbeddingsAsync(limited, search.Type, matched, scanLimit, ct));
        }
        catch (Exception ex) when (RanOutOfTime(ex, ct))
        {
            // Neither the exception nor its message is logged: Marten puts the statement and its values in it.
            Logger.LogWarning(
                "A semantic search read did not finish within the command timeout for tenant {Tenant}, type {Type}.",
                session.TenantId, search.Type);
            return new Reads(ReadStatus.TimedOut, new Matched(null, false));
        }
        finally
        {
            place.Dispose();
        }
    }

    /// <summary>
    /// An embedding holds no field values, so a filter is answered by the entries. Their ids are read under
    /// the same cap and in the same order as the in-memory scan, and only those are ranked. Past the cap the
    /// response says truncated, whichever path ranks.
    /// </summary>
    private static async Task<Matched> MatchingIdsAsync(
        IQuerySession reading, string type, IPublicContentFilter filter, int scanLimit, CancellationToken ct)
    {
        if (filter.IsEmpty)
        {
            return new Matched(null, false);
        }

        var matching = await filter.Apply(reading.Query<Content>()
                .Where(c => c.ContentType == type
                            && c.Status == ContentStatus.Published
                            && c.Sensitivity == SensitivityLevel.Public))
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .Take(scanLimit + 1)
            .ToListAsync(ct);

        return new Matched([.. matching.Take(scanLimit)], matching.Count > scanLimit);
    }

    /// <summary>
    /// A read that reached its command timeout, and nothing else that looks like one. Two shapes, both measured
    /// on Npgsql 9: the server ended the statement (<c>57014</c>, not under a cancellation), or Npgsql gave up
    /// waiting for the reply (<c>Exception while reading from stream</c> around <c>Timeout during reading
    /// attempt</c>, which Marten wraps). A full connection pool, a failed connect and a cancelled request carry
    /// a <see cref="TimeoutException"/> or a 57014 too and are not this. A server that accepts the connection and
    /// never answers its startup gives the second shape, so it counts. Never true once <paramref name="ct"/> is
    /// cancelled: a client that left while a connection was starting up gets the second shape too, with no
    /// cancellation anywhere in the chain.
    /// </summary>
    internal static bool RanOutOfTime(Exception exception, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        for (var e = exception; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case OperationCanceledException:
                    return false;
                case PostgresException { SqlState: PostgresErrorCodes.QueryCanceled }:
                    return true;
                case PostgresException:
                    return false;
                case NpgsqlException { InnerException: TimeoutException inner }
                    when string.Equals(e.Message, "Exception while reading from stream", StringComparison.Ordinal)
                         && string.Equals(inner.Message, "Timeout during reading attempt", StringComparison.Ordinal):
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Answers a search that was not run, with a fixed text that carries no query and no row. It is not cached
    /// anywhere, and a client is told when to come back.
    /// </summary>
    private async Task RefuseAsync(int status, int retryAfterSeconds, string message, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await Send.StringAsync(message, status, "text/plain; charset=utf-8", ct);
    }

    private static async Task<List<ContentEmbedding>> ReadEmbeddingsAsync(
        IQuerySession reading, string type, Matched matched, int scanLimit, CancellationToken ct)
    {
        // Ranking happens in memory, so the read is capped rather than trusting the type to be small.
        // One row past the cap tells a type that holds exactly the cap from one that holds more.
        // Ordered by id so the same subset is ranked on every request, which keeps a cached answer
        // and a fresh one in agreement.
        var embeddings = reading.Query<ContentEmbedding>().Where(e => e.ContentType == type);
        if (matched.Ids is { } ids)
        {
            embeddings = embeddings.Where(e => e.Id.In(ids));
        }

        return [.. await embeddings.OrderBy(e => e.Id).Take(scanLimit + 1).ToListAsync(ct)];
    }

    private async Task RankInMemoryAsync(Search search, Matched matched, List<ContentEmbedding> scanned, CancellationToken ct)
    {
        var scanLimit = Math.Clamp(Resolve<IOptions<AiOptions>>().Value.SemanticSearchScanLimit, 1, int.MaxValue - 1);
        var truncated = matched.Truncated || scanned.Count > scanLimit;

        List<(Guid Id, double Score)> ranked;
        try
        {
            ranked = scanned
                .Take(scanLimit)
                .Select(e => (e.Id, score: Vectors.Cosine(search.Vector, e.Vector)))
                .Where(x => x.score >= Floor)
                .OrderByDescending(x => x.score)
                .Take(search.Limit * 3) // buffer for the freshness filter below
                .ToList();
        }
        catch (VectorDimensionMismatchException ex)
        {
            AddError(ex.Message);
            await Send.ErrorsAsync(409, ct);
            return;
        }

        await RespondAsync(search, ranked, truncated, ct);
    }

    private async Task RespondAsync(Search search, List<(Guid Id, double Score)> ranked, bool truncated, CancellationToken ct)
    {
        var (results, hitIds) = await VisibleHitsAsync(ranked, search.Type, search.Def, search.Limit, ct);

        SetCache(search.Type, hitIds);
        await Send.OkAsync(new SemanticResponse(results, results.Count, search.Query) { Truncated = truncated }, ct);
    }

    private async Task<(List<SemanticHit> Results, List<Guid> HitIds)> VisibleHitsAsync(
        List<(Guid Id, double Score)> ranked, string type, ContentTypeDefinition def, int limit, CancellationToken ct)
    {
        // The vector is only a hint; the current content is the source of truth on visibility. The database
        // path already joined on it, and this read gives the slug and title, as they are now.
        var current = ranked.Count == 0
            ? new Dictionary<Guid, Content>()
            : (await session.LoadManyAsync<Content>(ct, ranked.Select(x => x.Id).ToArray())).ToDictionary(c => c.Id);

        var results = new List<SemanticHit>();
        var hitIds = new List<Guid>();
        foreach (var (id, score) in ranked)
        {
            if (!current.TryGetValue(id, out var c)
                || c.Status != ContentStatus.Published
                || c.Sensitivity != SensitivityLevel.Public) continue;
            // Slug and title are read off the entry as it is now, under the type's current rules,
            // not the copies stored at indexing: a field marked non-Public since then is not served.
            results.Add(new SemanticHit(type, PublicText.SlugValue(c, def), PublicText.TitleOf(c, def), Math.Round(score, 4)));
            hitIds.Add(c.Id);
            if (results.Count >= limit) break;
        }

        return (results, hitIds);
    }

    // The answer is built from the resolved tenant, and the X-Tenant header is read before the
    // host, so a shared cache keyed on the URL alone would serve one tenant's results to another.
    // A hit's entry id is tagged, not shown: each one is Published and Public, and delivery serves
    // its id on every other route.
    private void SetCache(string type, IEnumerable<Guid> hitIds)
    {
        HttpContext.Response.Headers.CacheControl = "public, max-age=60";
        HttpContext.Response.Headers.Vary = barakoCMS.Infrastructure.Multitenancy.TenantResolutionMiddleware.TenantHeader;
        DeliveryCache.Shared(
            HttpContext,
            DeliveryCacheClass.Short,
            hitIds.Select(CacheScope.Entry).Prepend(CacheScope.Type(type)));
    }
}
