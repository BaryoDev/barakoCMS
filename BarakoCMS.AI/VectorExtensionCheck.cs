using Marten;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.AI;

/// <summary>
/// Reads <c>pg_extension</c> once at start and says whether pgvector is installed in the database.
/// It only logs. <see cref="VectorStartup"/> is what acts on the answer.
/// </summary>
/// <remarks>
/// The owner job (<c>scripts/db-app-role.sql</c>) creates the extension. The API's role may not, so
/// this only looks.
/// </remarks>
internal static class VectorExtensionCheck
{
    internal const string Sql = "SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'vector')";

    internal const string Image = "pgvector/pgvector:pg16";

    internal static Task<bool?> RunAsync(IQuerySession session, ILogger logger, CancellationToken ct) =>
        RunAsync(async token => (await session.AdvancedSql.QueryAsync<bool>(Sql, token)).Single(), logger, ct);

    /// <summary>
    /// Logs and returns whether the extension exists, or null when the query failed. A failed read is a
    /// warning and never stops the start.
    /// </summary>
    internal static async Task<bool?> RunAsync(
        Func<CancellationToken, Task<bool>> exists, ILogger logger, CancellationToken ct)
    {
        try
        {
            var present = await exists(ct);
            if (present)
            {
                logger.LogInformation("Vector search in the database is available: the pgvector extension is installed.");
            }
            else
            {
                // Information, not a warning: with no extension semantic search keeps ranking in the
                // application, so a missing one costs nothing but the speed on a large type.
                logger.LogInformation(
                    "Vector search in the database is unavailable: the pgvector extension is not installed. "
                    + "Semantic search keeps its current path and is not affected. "
                    + "Run the postgres-extensions job on the {Image} image to create it.", Image);
            }

            return present;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read pg_extension, so whether pgvector is installed is unknown.");
            return null;
        }
    }
}
