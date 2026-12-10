using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;
using Microsoft.Extensions.Options;

namespace BarakoCMS.AI.Features;

public sealed record IndexResponse(string Type, int Indexed, int Skipped)
{
    /// <summary>True when the type has more entries than one call indexes. <c>POST /api/ai/reindex</c> walks all of them.</summary>
    public bool More { get; init; }
}

/// <summary>
/// POST /api/ai/index/{type} — (re)build the vector index for a content type in the current tenant.
/// Embeds each Published, document-Public entry from its Public fields only, the first 500 by id. Admin-only,
/// since it drives the embedding backend. Returns how many were indexed vs skipped (skips mean the backend gave
/// no vector for that item, or it has no public text), and whether the type has more entries than that: <c>POST /api/ai/reindex</c> is
/// the route that walks them all.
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

        // One past the cap, in id order, so a type with more entries is said to have more and the same ones come first.
        var items = await session.Query<Content>()
            .Where(c => c.ContentType == type
                        && c.Status == ContentStatus.Published
                        && c.Sensitivity == SensitivityLevel.Public)
            .OrderBy(c => c.Id)
            .Take(Cap + 1)
            .ToListAsync(ct);
        var more = items.Count > Cap;
        items = items.Take(Cap).ToList();

        var table = Resolve<VectorSearch>().WritableSql;
        var model = Resolve<IOptions<AiOptions>>().Value.EmbeddingModel;

        var made = await EmbeddingWriter.EmbedAsync(embed, def, items, ct);
        var written = EmbeddingWriter.Store(session, def, type, made, table, model);
        EmbeddingWriter.LogDocumentsOnly(Logger, written, type, table);

        await session.SaveChangesAsync(ct);
        await Send.OkAsync(new IndexResponse(type, written.Indexed, written.Skipped) { More = more }, ct);
    }
}
