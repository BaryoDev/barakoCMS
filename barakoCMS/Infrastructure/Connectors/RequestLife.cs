using barakoCMS.Models;

namespace barakoCMS.Infrastructure.Connectors;

internal static class RequestLife
{
    /// <summary>
    /// The request definitions that are not deleted. Every reader that runs, previews, resolves or
    /// lists a request goes through this, so a deleted one is out of reach until it is restored.
    /// </summary>
    internal static IQueryable<RequestDefinition> Live(this IQueryable<RequestDefinition> requests) =>
        requests.Where(r => r.DeletedAt == null);
}
