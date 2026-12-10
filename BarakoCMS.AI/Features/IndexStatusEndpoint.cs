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
/// caller's tenant and nothing else, and it never calls the embedding backend. It says where search ranks: in the database
/// when the table is ready and the vectors last stored are as long as the table's, otherwise in the application. That
/// reflects the last index run, not a live probe of the model. Ranked in the database it counts the table's rows and
/// says the model of each. Ranked in the application it counts the stored documents, which carry no model, and leaves
/// the model null.
/// </remarks>
internal sealed class IndexStatusEndpoint(IQuerySession session, IDocumentStore store, VectorSearch search, IOptions<AiOptions> options)
    : Endpoint<IndexStatusRequest, IndexStatusResponse>
{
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
    /// Where search ranks, from what the host already knows and with no call to the backend: the table's state and
    /// length, and the length of the vectors the model last produced, read from the newest stored embedding document of
    /// the tenant. The search route ranks in the database only for a ready table and a vector as long as the table's, so
    /// a stored length that differs says application. With nothing stored the table's own state decides. It reflects the
    /// last index run, not a live probe of the model.
    /// </summary>
    private async Task<string> RankingAsync(CancellationToken ct)
    {
        if (search.ReadySql is not { } sql)
        {
            return "application";
        }

        var newest = (await session.Query<ContentEmbedding>().OrderByDescending(e => e.UpdatedAt).Take(1).ToListAsync(ct)).FirstOrDefault();
        return newest is null || newest.Vector.Length == sql.Dimensions ? "database" : "application";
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
