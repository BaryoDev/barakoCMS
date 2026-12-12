using Serilog;

namespace barakoCMS.Infrastructure.Logging;

/// <summary>
/// How a host installs the request log mask. Every host calls this on each Serilog configuration it builds,
/// the static logger and the host's own, so a request line carries no credential from a path or a query.
/// <c>RequestLogMaskSourceTests</c> fails for a host whose logger setup does not call it.
/// </summary>
public static class RequestLogMask
{
    /// <summary>Masks the credentials a request carries in its path or query in every event this logger writes.</summary>
    public static LoggerConfiguration MaskRequestCredentials(this LoggerConfiguration configuration) =>
        configuration.Enrich.With<RequestPathEnricher>();
}
