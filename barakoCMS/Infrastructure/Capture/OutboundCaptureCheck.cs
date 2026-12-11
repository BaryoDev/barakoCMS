using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>One seam that would send from a scratch scope, and why.</summary>
/// <param name="Seam">The service, such as <c>IEmailService</c>.</param>
/// <param name="Found">The type a scratch scope resolved, or the reason it could not be resolved.</param>
internal sealed record UncapturedSeam(string Seam, string Found);

/// <summary>What <see cref="OutboundCaptureCheck.Run"/> found.</summary>
internal sealed record OutboundCaptureReport(IReadOnlyList<UncapturedSeam> Uncaptured, DateTimeOffset At)
{
    /// <summary>True when every seam captures in a scratch scope.</summary>
    public bool Ok => Uncaptured.Count == 0;

    /// <summary>A sentence that names each seam that does not, for a log line or an answer.</summary>
    public string Describe() => Ok
        ? "Every outbound seam captures in a test run."
        : "These outbound seams would send from a test run: "
          + string.Join("; ", Uncaptured.Select(u => $"{u.Seam} resolves to {u.Found}"))
          + ". A registration made after AddBarakoCMS, or a singleton, is not swapped.";
}

/// <summary>
/// Resolves every outbound seam in a scope of a scratch tenant and names each one that is not a capturing
/// implementation. A seam that would send from a test run is found here, by name, and nothing is sent to find it.
/// </summary>
/// <remarks>
/// The HTTP factory is checked by building the handler chain of every client name it knows, the default name and one it
/// does not, and reading it: <see cref="OutboundCaptureHandler"/> has to come first, behind only the handlers the factory
/// itself puts in front. A factory that is not Microsoft's, which cannot be read this way, is reported as one seam.
/// It never throws: a seam that cannot be resolved is reported as one. The result is kept, so a caller can read the
/// last one without running the check again, and a later slice can run it again before a run starts.
/// </remarks>
internal sealed class OutboundCaptureCheck(IServiceProvider services)
{
    private volatile OutboundCaptureReport? _last;

    /// <summary>The result of the last <see cref="Run"/>, or null before the first.</summary>
    public OutboundCaptureReport? Last => _last;

    public OutboundCaptureReport Run()
    {
        var uncaptured = new List<UncapturedSeam>();

        try
        {
            using var scope = services.CreateScopeForTenant(ScratchTenants.NewSlug());
            foreach (var type in OutboundCaptureSwap.SeamTypes)
            {
                uncaptured.AddRange(Inspect(scope.ServiceProvider, type));
            }

            uncaptured.AddRange(InspectHttp());
        }
        catch (Exception ex)
        {
            uncaptured.Add(new UncapturedSeam("(all)", $"a scratch scope could not be made ({ex.GetType().Name})"));
        }

        return _last = new OutboundCaptureReport(uncaptured, DateTimeOffset.UtcNow);
    }

    private IEnumerable<UncapturedSeam> InspectHttp()
    {
        if (services.GetService<IHttpClientFactory>() is not { } factory)
        {
            return [];
        }

        if (factory is not IHttpMessageHandlerFactory handlers)
        {
            return [new UncapturedSeam(nameof(IHttpClientFactory), $"{factory.GetType().Name}, whose clients cannot be read")];
        }

        var found = new List<UncapturedSeam>();
        foreach (var name in HttpClientNames())
        {
            try
            {
                if (!CaptureIsOutermost(handlers.CreateHandler(name)))
                {
                    found.Add(new UncapturedSeam($"HttpClient '{name}'", "a handler chain without the capture handler in front"));
                }
            }
            catch (Exception ex)
            {
                found.Add(new UncapturedSeam($"HttpClient '{name}'", $"nothing: it could not be built ({ex.GetType().Name})"));
            }
        }

        return found;
    }

    /// <summary>
    /// The one name the check asks for that nothing registered. It is fixed because the factory keeps the options of every
    /// name it is asked for for the life of the process, so a name made for each run would grow the cache without bound.
    /// </summary>
    internal const string ProbeName = "barako-capture-check";

    /// <summary>
    /// Every name a client is registered with settings under, the default name, and the probe name. A client registered with no
    /// settings has the chain of the default name, so it is covered by that one. A module that writes the factory's options
    /// by hand is not listed here.
    /// </summary>
    private IEnumerable<string> HttpClientNames() =>
        services.GetServices<IConfigureOptions<HttpClientFactoryOptions>>()
            .OfType<ConfigureNamedOptions<HttpClientFactoryOptions>>()
            .Select(o => o.Name ?? string.Empty)
            .Append(Options.DefaultName)
            .Append(ProbeName)
            .Distinct(StringComparer.Ordinal);

    /// <summary>Whether the first handler that is not one of the factory's own is the capture handler.</summary>
    private static bool CaptureIsOutermost(HttpMessageHandler chain)
    {
        for (var handler = chain; handler is not null; handler = (handler as DelegatingHandler)?.InnerHandler)
        {
            if (handler is OutboundCaptureHandler)
            {
                return true;
            }

            if (handler.GetType().Namespace?.StartsWith("Microsoft.Extensions.Http", StringComparison.Ordinal) != true)
            {
                return false;
            }
        }

        return false;
    }

    private static IEnumerable<UncapturedSeam> Inspect(IServiceProvider scoped, Type seam)
    {
        object? resolved;

        try
        {
            resolved = scoped.GetService(seam);
        }
        catch (Exception ex)
        {
            return [new UncapturedSeam(seam.Name, $"nothing: it could not be resolved ({ex.GetType().Name})")];
        }

        var found = new List<UncapturedSeam>();
        // A file store the host left as core's own refuses everything and holds nothing, so it has nothing to capture.
        if (resolved is not ICapturingSeam && !(seam == typeof(IFileStore) && resolved is NoFileStore))
        {
            found.Add(new UncapturedSeam(seam.Name, resolved?.GetType().Name ?? "nothing"));
        }

        // The Request action reaches the delivery log through the sender, so a host's own sender that carries it is a seam too.
        if (seam == typeof(IConnectorSender) && resolved is IConnectorDeliverySender and not ICapturingSeam)
        {
            found.Add(new UncapturedSeam(nameof(IConnectorDeliverySender), resolved.GetType().Name));
        }

        return found;
    }
}

/// <summary>
/// Runs <see cref="OutboundCaptureCheck"/> once as the host starts and logs what it found. A host that worked before
/// still starts: the check logs and does not throw.
/// </summary>
internal sealed class OutboundCaptureCheckService(OutboundCaptureCheck check, ILogger<OutboundCaptureCheckService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var report = check.Run();

        if (report.Ok)
        {
            logger.LogDebug("{Result}", report.Describe());
        }
        else
        {
            logger.LogWarning("{Result}", report.Describe());
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
