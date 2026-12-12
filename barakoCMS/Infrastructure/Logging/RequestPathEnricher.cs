using Serilog.Core;
using Serilog.Events;

namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// Masks the credentials a request can carry in its path or query (a callback address's id, an action link's
/// token, a credential query parameter) in the request path ASP.NET Core's hosting scope puts on every event
/// logged inside a request (<c>RequestPath</c>, which includes a path base), and in a <c>Path</c>,
/// <c>RawTarget</c> or <c>QueryString</c> property, with <see cref="LogSafe.MaskSecrets"/>. The hosting log's
/// "Request starting" line is rendered from those properties, so it is masked too.
/// </summary>
/// <remarks>
/// Serilog adds the scope's properties when the event is built and runs its enrichers after, so the
/// value seen here is the raw path and the one written to any sink is the safe one. Without this, a
/// sink that renders properties would hold the callback id or the link token of every line logged during
/// such a request, by any logger.
/// </remarks>
internal sealed class RequestPathEnricher : ILogEventEnricher
{
    private static readonly string[] Paths = ["RequestPath", "Path", "RawTarget", "QueryString"];

    /// <summary>The request's own path, from the event, for a query that is logged apart from its path.</summary>
    private static string? RouteOf(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("Path", out var path) && path is ScalarValue { Value: string p } ? p
        : logEvent.Properties.TryGetValue("RequestPath", out var request) && request is ScalarValue { Value: string r } ? r
        : null;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var name in Paths)
        {
            // Only a value that holds a credential is touched; every other value stays as it was.
            if (!logEvent.Properties.TryGetValue(name, out var found)
                || found is not ScalarValue { Value: string path }
                || LogSafe.MaskSecrets(path, RouteOf(logEvent)) is not { } safe
                || ReferenceEquals(safe, path))
            {
                continue;
            }

            logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(name, safe));
        }
    }
}
