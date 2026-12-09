using Serilog.Core;
using Serilog.Events;

namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// Masks the id of a workflow callback address in the request path ASP.NET Core's hosting scope puts on
/// every event logged inside a request (<c>RequestPath</c>, which includes a path base), and in a <c>Path</c>
/// or <c>RawTarget</c> property, with <see cref="LogSafe.MaskCallback"/>.
/// </summary>
/// <remarks>
/// Serilog adds the scope's properties when the event is built and runs its enrichers after, so the
/// value seen here is the raw path and the one written to any sink is the safe one. Without this, a
/// sink that renders properties would hold the callback id of every line logged during a callback
/// request, by any logger.
/// </remarks>
internal sealed class RequestPathEnricher : ILogEventEnricher
{
    private static readonly string[] Paths = ["RequestPath", "Path", "RawTarget"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var name in Paths)
        {
            // Only a value that holds a callback address is touched; every other value stays as it was.
            if (!logEvent.Properties.TryGetValue(name, out var found)
                || found is not ScalarValue { Value: string path }
                || !LogSafe.IsCallbackPath(path))
            {
                continue;
            }

            logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(name, LogSafe.MaskCallback(path)));
        }
    }
}
