using Serilog.Core;
using Serilog.Events;

namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// Rewrites the request path ASP.NET Core's hosting scope puts on every event logged inside a request
/// (<c>RequestPath</c>), and a <c>Path</c> or <c>RawTarget</c> property that holds a workflow callback
/// address, through <see cref="LogSafe.Path"/>.
/// </summary>
/// <remarks>
/// Serilog adds the scope's properties when the event is built and runs its enrichers after, so the
/// value seen here is the raw path and the one written to any sink is the safe one. Without this, a
/// sink that renders properties would hold the callback id of every line logged during a callback
/// request, by any logger.
/// </remarks>
internal sealed class RequestPathEnricher : ILogEventEnricher
{
    private const string RequestPath = "RequestPath";
    private static readonly string[] AlsoPaths = ["Path", "RawTarget"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        Rewrite(logEvent, propertyFactory, RequestPath, onlyCallbacks: false);

        foreach (var name in AlsoPaths) Rewrite(logEvent, propertyFactory, name, onlyCallbacks: true);
    }

    private static void Rewrite(LogEvent logEvent, ILogEventPropertyFactory factory, string name, bool onlyCallbacks)
    {
        if (!logEvent.Properties.TryGetValue(name, out var found) || found is not ScalarValue { Value: string path }) return;
        if (onlyCallbacks && !LogSafe.IsCallbackPath(path)) return;

        var safe = LogSafe.Path(path);
        if (!string.Equals(safe, path, StringComparison.Ordinal)) logEvent.AddOrUpdateProperty(factory.CreateProperty(name, safe));
    }
}
