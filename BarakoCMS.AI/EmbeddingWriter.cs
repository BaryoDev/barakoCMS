using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.AI;

/// <summary>
/// An entry and the vector the embedding backend made for it, or null when it made none. <paramref name="Sent"/> is
/// false when the entry has no public text, so the backend was never asked.
/// </summary>
internal sealed record Embedded(Content Entry, float[]? Vector, bool Sent = true);

/// <summary>
/// What the index route and the reindex job share: embed an entry from its Public fields, and store the vector
/// as a <see cref="ContentEmbedding"/> document and, when the database has pgvector, as a row of the vectors
/// table in the same save.
/// </summary>
internal static class EmbeddingWriter
{
    /// <summary>
    /// Embeds each entry in turn. No session is open while the backend answers, so no connection is held. An entry with
    /// no public text is not sent: the backend has nothing to say about it, and it is counted as skipped.
    /// </summary>
    public static async Task<List<Embedded>> EmbedAsync(
        IEmbeddingClient embed, ContentTypeDefinition def, IEnumerable<Content> entries, CancellationToken ct)
    {
        var made = new List<Embedded>();
        foreach (var entry in entries)
        {
            var text = PublicText.ToEmbeddableText(entry, def);
            made.Add(string.IsNullOrWhiteSpace(text)
                ? new Embedded(entry, null, Sent: false)
                : new Embedded(entry, await embed.EmbedAsync(text, ct)));
        }

        return made;
    }

    /// <summary>
    /// Stores the vectors of <paramref name="made"/> in <paramref name="session"/>'s own save. Entries with no
    /// vector are counted as skipped. A vector of another length than the table holds is stored as a document
    /// only, and counted in <c>DocumentsOnly</c>.
    /// </summary>
    public static Written Store(
        IDocumentSession session, ContentTypeDefinition def, string type, IEnumerable<Embedded> made, VectorSql? table, string model)
    {
        int indexed = 0, skipped = 0, documentsOnly = 0;
        foreach (var (entry, vector, _) in made)
        {
            if (vector is null)
            {
                skipped++;
                continue;
            }

            if (!StoreOne(session, entry, def, type, vector, table, model))
            {
                documentsOnly++;
            }

            indexed++;
        }

        return new Written(indexed, skipped, documentsOnly);
    }

    /// <summary>One line per batch, so a host whose model makes another length than the table does not log one per entry.</summary>
    public static void LogDocumentsOnly(ILogger logger, Written written, string type, VectorSql? table)
    {
        if (written.DocumentsOnly > 0 && table is not null)
        {
            logger.LogInformation(
                "{Count} entries of {Type} were stored as embedding documents only: the model returned vectors of another length than the {Dimensions} "
                + "of Modules:AI:EmbeddingDimensions, so they are ranked in the application. Set the key to the model's length and restart to rank them in the database.",
                written.DocumentsOnly, type, table.Dimensions);
        }
    }

    private static bool StoreOne(
        IDocumentSession session, Content c, ContentTypeDefinition def, string type, float[] vector, VectorSql? table, string model)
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

/// <summary>What one batch of embeddings did.</summary>
internal readonly record struct Written(int Indexed, int Skipped, int DocumentsOnly);
