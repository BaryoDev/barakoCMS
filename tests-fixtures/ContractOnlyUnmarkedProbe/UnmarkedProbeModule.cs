using barakoCMS.Modules;
using FastEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

// Namespace shared with the marked probe, so the OpenAPI tag the suite already ignores covers this one.
namespace ContractOnlyProbe;

/// <summary>A module in a contract-only library with no module assembly attribute.</summary>
public sealed class UnmarkedProbeModule : IBarakoModule
{
    public const string ModuleName = "Unmarked Probe";

    public string Name => ModuleName;

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
        services.AddSingleton<UnmarkedProbeService>();
}

/// <summary>Registered only by <see cref="UnmarkedProbeModule"/>, so a host that skips the module cannot resolve it.</summary>
public sealed class UnmarkedProbeService
{
    public string Answer => "pong";
}

/// <summary>Needs a service only the module registers, so a mapped route here answers 500, not 404.</summary>
public sealed class UnmarkedPingEndpoint(UnmarkedProbeService service) : EndpointWithoutRequest<UnmarkedPingResponse>
{
    public const string Route = "/api/probe/unmarked/ping";

    public override void Configure()
    {
        Get(Route);
        AllowAnonymous();
    }

    public override Task HandleAsync(CancellationToken ct) =>
        Send.OkAsync(new UnmarkedPingResponse(service.Answer), ct);
}

public sealed record UnmarkedPingResponse(string Answer);
