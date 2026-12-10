using System.Globalization;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI.Features;

internal sealed class IndexStatusRequest
{
    public string Type { get; set; } = string.Empty;
}

/// <summary>
/// GET /api/ai/index/{type}: what the caller's tenant has indexed for one content type, under which model, and how
/// old it is, with the tenant's latest reindex job.
/// </summary>
/// <remarks>
/// Counts only entries that are Published and Public now, since those are the ones search can return. It reads the
/// caller's tenant and nothing else. It says where search ranks by the rule the search route uses: in the database when
/// the table is ready and a vector of the configured model is as long as the table's, so it asks the backend for one
/// short vector. Ranked in the database it counts the table's rows and says the model of each. Ranked in the
/// application it counts the stored documents, which carry no model, and leaves the model null.
/// </remarks>
internal sealed class IndexStatusEndpoint(
    IQuerySession session, IDocumentStore store, VectorSearch search, IOptions<AiOptions> options, IEmbeddingClient embed)
    : Endpoint<IndexStatusRequest, IndexStatusResponse>
{
    /// <summary>How long the probe for the model's vector length may take. The route does not wait on a slow backend.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    public override void Configure()
    {
        Get("/api/ai/index/{type}");
        Definition.RequireCapability(AiCapabilities.ManageSearchIndex, AiCapabilities.Defaults.LegacyRoles);
    }

    public override async Task HandleAsync(IndexStatusRequest req, CancellationToken ct)
    {
        ContentTypeDefinition? def;
        try
        {
            def = await TypeLookup.FindAsync(session, req.Type, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException ambiguous)
        {
            AddError(ambiguous.Message);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        if (def is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var model = options.Value.EmbeddingModel;
        var entries = await session.Query<Content>().CountAsync(
            c => c.ContentType == def.Name && c.Status == ContentStatus.Published && c.Sensitivity == SensitivityLevel.Public, ct);
        var ranking = await RankingAsync(ct);
        var indexed = await ReadIndexedAsync(def.Name, ranking == "database", ct);
        var counted = indexed.Sum(i => i.Entries);
        var latest = (await session.Query<ReindexJob>().OrderByDescending(j => j.CreatedAt).Take(1).ToListAsync(ct)).FirstOrDefault();

        await Send.OkAsync(new IndexStatusResponse
        {
            Type = def.Name,
            Model = model,
            Dimensions = options.Value.EmbeddingDimensions,
            Ranking = ranking,
            Entries = entries,
            Indexed = indexed,
            NotIndexed = Math.Max(0, entries - counted),
            OtherModel = indexed.Where(i => i.Model is not null && i.Model != model).Sum(i => i.Entries),
            Job = latest is null ? null : ReindexJobResponse.From(latest),
        }, ct);
    }

    /// <summary>
    /// The search route ranks in the database only for a ready table and a query vector as long as the table's. A model
    /// that makes vectors of another length is ranked from the stored documents, so the status says application. When
    /// the backend gives no vector, search answers no results either way, and the state of the table decides.
    /// </summary>
    private async Task<string> RankingAsync(CancellationToken ct)
    {
        if (search.ReadySql is not { } sql)
        {
            return "application";
        }

        if (!embed.IsConfigured)
        {
            return "database";
        }

        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(ProbeTimeout);
        float[]? vector;
        try
        {
            vector = await embed.EmbedAsync("index status", probe.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            vector = null;
        }

        return vector is null || (vector.Length == sql.Dimensions && VectorQuery.IsUsable(vector)) ? "database" : "application";
    }

    private async Task<List<IndexedModel>> ReadIndexedAsync(string type, bool inDatabase, CancellationToken ct)
    {
        var tenant = session.TenantId;
        var published = (int)ContentStatus.Published;
        var visible = (int)SensitivityLevel.Public;
        if (inDatabase && search.WritableSql is { } table)
        {
            var rows = await session.AdvancedSql.QueryAsync<string>(table.IndexStatus, ct, tenant, type, published, visible);
            return rows.Select(row => Parse(row, withModel: true)).ToList();
        }

        var schema = store.Options.DatabaseSchemaName;
        if (!VectorSql.IsIdentifier(schema))
        {
            return [];
        }

        var documents = (await session.AdvancedSql.QueryAsync<string>(
            new VectorSql(schema, schema, options.Value.EmbeddingDimensions).DocumentStatus,
            ct, tenant, type, published, visible)).Single();
        var one = Parse(documents, withModel: false);
        return one.Entries == 0 ? [] : [one];
    }

    private static IndexedModel Parse(string row, bool withModel)
    {
        var parts = row.Split('|', withModel ? 5 : 4);
        return new IndexedModel
        {
            Entries = int.Parse(parts[0], CultureInfo.InvariantCulture),
            ChangedSinceIndexed = int.Parse(parts[1], CultureInfo.InvariantCulture),
            OldestIndexedAt = Stamp(parts[2]),
            NewestIndexedAt = Stamp(parts[3]),
            Model = withModel ? parts[4] : null,
        };
    }

    private static DateTimeOffset? Stamp(string text) =>
        text.Length == 0 ? null : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
