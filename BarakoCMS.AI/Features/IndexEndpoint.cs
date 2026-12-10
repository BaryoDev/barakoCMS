using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI.Features;

public sealed record IndexResponse(string Type, int Indexed, int Skipped);

/// <summary>
/// POST /api/ai/index/{type} — (re)build the vector index for a content type in the current tenant.
/// Embeds each Published, document-Public entry from its Public fields only. Admin-only, since it drives
/// the embedding backend. Returns how many were indexed vs skipped (skips mean the backend was
/// unreachable for that item).
/// Each vector is written as a <see cref="ContentEmbedding"/> document and, when the database has pgvector, as
/// a row of the vectors table in the same save.
/// </summary>
public class IndexEndpoint(IDocumentSession session, IEmbeddingClient embed) : EndpointWithoutRequest<IndexResponse>
{
    private const int Cap = 500;

    public override void Configure()
    {
        Post("/api/ai/index/{type}");
        Definition.RequireCapability(
            AiCapabilities.ManageSearchIndex, AiCapabilities.Defaults.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var type = Route<string>("type") ?? string.Empty;

        if (!embed.IsConfigured)
        {
            await Send.ResponseAsync(new IndexResponse(type, 0, 0), 503, ct);
            return;
        }

        ContentTypeDefinition? def;
        try
        {
            def = await TypeLookup.FindAsync(session, type, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException ambiguous)
        {
            AddError(ambiguous.Message);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        if (def is null) { await Send.NotFoundAsync(ct); return; }

        // The stored name, whatever case the route used: content and embeddings carry it as written.
        type = def.Name;

        var items = await session.Query<Content>()
            .Where(c => c.ContentType == type
                        && c.Status == ContentStatus.Published
                        && c.Sensitivity == SensitivityLevel.Public)
            .Take(Cap)
            .ToListAsync(ct);

        var table = Resolve<VectorSearch>().WritableSql;
        var model = Resolve<IOptions<AiOptions>>().Value.EmbeddingModel;

        int indexed = 0, skipped = 0, documentsOnly = 0;
        foreach (var c in items)
        {
            var vector = await embed.EmbedAsync(PublicText.ToEmbeddableText(c, def), ct);
            if (vector is null) { skipped++; continue; }

            if (!Store(c, def, type, vector, table, model)) { documentsOnly++; }

            indexed++;
        }

        if (documentsOnly > 0 && table is not null)
        {
            Logger.LogInformation(
                "{Count} entries of {Type} were stored as embedding documents only: the model returned vectors of another length than the {Dimensions} "
                + "of Modules:AI:EmbeddingDimensions, so they are ranked in the application. Set the key to the model's length and restart to rank them in the database.",
                documentsOnly, type, table.Dimensions);
        }

        await session.SaveChangesAsync(ct);
        await Send.OkAsync(new IndexResponse(type, indexed, skipped), ct);
    }

    /// <summary>
    /// Stores the entry's embedding document and, with the vectors table in use, its row, in the session's own
    /// save. False when only the document was stored, for a vector of another length than the table holds:
    /// it cannot go in the table, and a search of that length reads documents only, as it did before the table.
    /// </summary>
    private bool Store(Content c, ContentTypeDefinition def, string type, float[] vector, VectorSql? table, string model)
    {
        session.Store(new ContentEmbedding
        {
            Id = c.Id,
            ContentType = type,
            Slug = PublicText.SlugValue(c, def),
            Title = PublicText.TitleOf(c, def),
            Vector = vector,
            UpdatedAt = DateTime.UtcNow,
        });
        if (table is null || vector.Length != table.Dimensions)
        {
            return table is null;
        }

        VectorQuery.QueueWrite(session, table, c.Id, type, model, vector);
        return true;
    }
}
