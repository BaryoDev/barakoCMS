using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Connectors;

internal static class ConnectorLife
{
    /// <summary>
    /// The connectors that are not deleted. Every reader that sends, resolves or lists a connector
    /// goes through this, so a deleted one and the secrets it still holds are out of reach until it
    /// is restored.
    /// </summary>
    internal static IQueryable<Connector> Live(this IQueryable<Connector> connectors) =>
        connectors.Where(c => c.DeletedAt == null);

    /// <summary>
    /// The refusal a send gives for a connector deleted after the caller loaded it. A deleted
    /// connector still holds its secrets, so the sender refuses it itself rather than trusting every
    /// caller to have filtered.
    /// </summary>
    internal static string DeletedRefusal(Connector connector) =>
        $"Connector '{connector.Slug}' does not exist: it is deleted.";
}
