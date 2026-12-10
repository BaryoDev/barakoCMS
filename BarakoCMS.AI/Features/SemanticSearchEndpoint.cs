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
/// A search that cannot get a place among the ones ranking answers 429, and one whose database ranking runs
/// past <see cref="AiOptions.SemanticSearchTimeoutSeconds"/> answers 503, both with Retry-After and neither cached.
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

        // Read once, so the place taken below and the path chosen after the embedding agree. Only a search that
        // may rank in the database takes a place: the in-application path reads a bounded number of rows.
        // Taken before the embedding call, so a refused search costs neither a model call nor a connection.
        var sql = Resolve<VectorSearch>().ReadySql;
        var place = sql is null ? null : Resolve<SemanticRankingGate>().TryEnter(session.TenantId);
        if (sql is not null && place is null)
        {
            await RefuseAsync(StatusCodes.Status429TooManyRequests, BusyRetryAfterSeconds, BusyMessage, ct);
            return;
        }

        // Every path out gives the place back before it sends, so the next search is not refused by one that
        // has already answered, and the finally covers an exception.
        try
        {
            await EmbedAndRankAsync(new Ask(type, q, def, limit, filter), sql, place, ct);
        }
        finally
        {
            place?.Dispose();
        }
    }

    private sealed record Ask(string Type, string Query, ContentTypeDefinition Def, int Limit, IPublicContentFilter Filter);

    private async Task EmbedAndRankAsync(Ask ask, VectorSql? sql, SemanticRankingGate.Place? place, CancellationToken ct)
    {
        var queryVector = await embed.EmbedAsync(ask.Query, ct);
        if (queryVector is null)
        {
            place?.Dispose();
            await Send.OkAsync(new SemanticResponse(Array.Empty<SemanticHit>(), 0, ask.Query), ct);
            return;
        }

        var scanLimit = Math.Clamp(Resolve<IOptions<AiOptions>>().Value.SemanticSearchScanLimit, 1, int.MaxValue - 1);
        var matched = await MatchingIdsAsync(ask.Type, ask.Filter, scanLimit, ct);
        if (matched.Ids is { Length: 0 })
        {
            place?.Dispose();
            SetCache(ask.Type, []);
            await Send.OkAsync(new SemanticResponse(Array.Empty<SemanticHit>(), 0, ask.Query), ct);
            return;
        }

        var search = new Search(ask.Type, ask.Query, ask.Def, ask.Limit, queryVector);

        // Only a query the table can hold goes to the database. A host whose model makes vectors of another
        // length than Modules:AI:EmbeddingDimensions keeps ranking the stored documents here, as it did before.
        if (sql is not null && queryVector.Length == sql.Dimensions && VectorQuery.IsUsable(queryVector))
        {
            await RankInDatabaseAsync(sql, search, matched, place, ct);
            return;
        }

        // The in-memory path stays for a host with no pgvector, one older than 0.8.0, the time before the
        // table is ready, and vectors of another length than the table. It reads a bounded number of
        // rows, as #620 made it.
        place?.Dispose();
        await RankInMemoryAsync(search, matched, scanLimit, ct);
    }

    private sealed record Search(string Type, string Query, ContentTypeDefinition Def, int Limit, float[] Vector);

    /// <summary>The entries a <c>filter[...]</c> matches, at most <c>scanLimit</c> of them, or null ids when there is no filter.</summary>
    private sealed record Matched(Guid[]? Ids, bool Truncated);

    /// <summary>
    /// An embedding holds no field values, so a filter is answered by the entries. Their ids are read under
    /// the same cap and in the same order as the in-memory scan, and only those are ranked. Past the cap the
    /// response says truncated, whichever path ranks.
    /// </summary>
    private async Task<Matched> MatchingIdsAsync(
        string type, IPublicContentFilter filter, int scanLimit, CancellationToken ct)
    {
        if (filter.IsEmpty)
        {
            return new Matched(null, false);
        }

        var matching = await filter.Apply(session.Query<Content>()
                .Where(c => c.ContentType == type
                            && c.Status == ContentStatus.Published
                            && c.Sensitivity == SensitivityLevel.Public))
            .OrderBy(c => c.Id)
            .Select(c => c.Id)
            .Take(scanLimit + 1)
            .ToListAsync(ct);

        return new Matched([.. matching.Take(scanLimit)], matching.Count > scanLimit);
    }

    private async Task RankInDatabaseAsync(
        VectorSql sql, Search search, Matched matched, SemanticRankingGate.Place? place, CancellationToken ct)
    {
        var options = Resolve<IOptions<AiOptions>>().Value;
        List<VectorHit> hits;

        // A session of its own for the one ranking statement, disposed before the reads below, so the
        // ranking and the reads never hold two connections at once. Its command timeout is the setting and
        // applies to nothing else: Npgsql then sends a cancel request for the statement and keeps the
        // connection, and a ranking that ran out of time is told apart from a client that left below.
        try
        {
            await using var ranking = Resolve<IDocumentStore>().LightweightSession(
                new Marten.Services.SessionOptions { TenantId = session.TenantId, Timeout = options.SemanticSearchTimeoutSeconds });
            hits = await VectorQuery.RankAsync(
                ranking, sql, search.Type, options.EmbeddingModel, search.Vector, search.Limit, matched.Ids, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && RanOutOfTime(ex))
        {
            place?.Dispose();

            // Neither the exception nor its message is logged: Marten puts the statement and its values in it.
            Logger.LogWarning(
                "A semantic search ranking ran past {Seconds} seconds for tenant {Tenant}, type {Type}.",
                options.SemanticSearchTimeoutSeconds, session.TenantId, search.Type);
            await RefuseAsync(StatusCodes.Status503ServiceUnavailable, TimeoutRetryAfterSeconds, TimeoutMessage, ct);
            return;
        }

        place?.Dispose();

        if (hits.Count == 0 && await VectorQuery.NeedsReindexAsync(session, sql, search.Type, options.EmbeddingModel, ct))
        {
            AddError(
                $"The index holds no vectors of {sql.Dimensions} dimensions for model {options.EmbeddingModel} in this type. "
                + "It was built with a different embedding model, so reindex it.");
            await Send.ErrorsAsync(409, ct);
            return;
        }

        await RespondAsync(search, hits.Select(h => (h.Id, h.Score)).ToList(), matched.Truncated, ct);
    }

    /// <summary>
    /// A statement that ran out of its command timeout, whether Npgsql ended it (a timeout inside an
    /// <see cref="NpgsqlException"/>, which Marten wraps) or the server did (<c>57014</c>). The caller checks first that
    /// the client has not gone: a cancelled request ends the statement the same way.
    /// </summary>
    private static bool RanOutOfTime(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is TimeoutException or PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
            {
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

    private async Task RankInMemoryAsync(Search search, Matched matched, int scanLimit, CancellationToken ct)
    {
        // Ranking happens in memory, so the read is capped rather than trusting the type to be small.
        // One row past the cap tells a type that holds exactly the cap from one that holds more.
        // Ordered by id so the same subset is ranked on every request, which keeps a cached answer
        // and a fresh one in agreement.
        var embeddings = session.Query<ContentEmbedding>().Where(e => e.ContentType == search.Type);
        if (matched.Ids is { } ids)
        {
            embeddings = embeddings.Where(e => e.Id.In(ids));
        }

        var scanned = await embeddings
            .OrderBy(e => e.Id)
            .Take(scanLimit + 1)
            .ToListAsync(ct);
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
