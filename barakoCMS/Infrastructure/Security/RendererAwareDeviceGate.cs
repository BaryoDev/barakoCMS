using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// The device gate every sign-in goes through, with one rule added: a sign-in a renderer completes
/// for its visitor does not record device trust.
/// </summary>
/// <remarks>
/// <para>
/// The device the CMS sees on such a request is the renderer's own connection, so trusting it would
/// mark the renderer's address as a known device for that account, and the next sign-in from any
/// visitor of that renderer would skip the device check. The sign-in itself still succeeds, with no
/// device claim on the token, as it does when no device gate is installed.
/// </para>
/// <para>
/// A verified renderer request is the one the rate limiter already counts per visitor: the renderer
/// key matches and the visitor header is one IP literal (<see cref="RateLimitSetup.TrustedVisitorIp"/>).
/// A request that only claims to be one, with a wrong or missing key or a bad visitor header, is a
/// direct request and is trusted as before. Password sign-in is checked as before on either path.
/// </para>
/// <para>
/// The rule is here and not at each call site so a new sign-in path cannot forget it. It wraps whatever
/// gate a module registered, once all modules have registered.
/// </para>
/// </remarks>
internal sealed class RendererAwareDeviceGate(
    IDeviceGate inner, IHttpContextAccessor http, RendererRequests renderer) : IDeviceGate
{
    internal const string InnerKey = "barako.device-gate.inner";

    public Task<IReadOnlyList<Claim>> TrustOnOtpAsync(User user, DeviceContext device, CancellationToken ct) =>
        http.HttpContext is { } context && renderer.IsVerified(context)
            ? Task.FromResult<IReadOnlyList<Claim>>([])
            : inner.TrustOnOtpAsync(user, device, ct);

    public Task<DeviceGateResult> EvaluatePasswordAsync(User user, DeviceContext device, CancellationToken ct) =>
        inner.EvaluatePasswordAsync(user, device, ct);

    /// <summary>
    /// Puts this in front of the gate registered last, a module's or the default, so it is the one
    /// every caller resolves.
    /// </summary>
    internal static void Add(IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(_ => new RendererRequests(RateLimitSetup.RendererKeyHashOf(configuration)));

        var registered = services.Last(d => d.ServiceType == typeof(IDeviceGate) && !d.IsKeyedService);
        services.Remove(registered);
        services.Add(Keyed(registered));
        services.AddScoped<IDeviceGate>(sp => new RendererAwareDeviceGate(
            sp.GetRequiredKeyedService<IDeviceGate>(InnerKey),
            sp.GetRequiredService<IHttpContextAccessor>(),
            sp.GetRequiredService<RendererRequests>()));
    }

    private static ServiceDescriptor Keyed(ServiceDescriptor d) => d switch
    {
        { ImplementationType: { } type } => new(typeof(IDeviceGate), InnerKey, type, d.Lifetime),
        { ImplementationInstance: { } instance } => new(typeof(IDeviceGate), InnerKey, instance),
        _ => new(typeof(IDeviceGate), InnerKey, (sp, _) => d.ImplementationFactory!(sp), d.Lifetime),
    };
}

/// <summary>Whether a request is a verified renderer request, by the rate limiter's own check.</summary>
/// <param name="rendererKeyHash">The hash of <c>RateLimiting:Renderer:Key</c>, or null when none is set.</param>
internal sealed class RendererRequests(byte[]? rendererKeyHash)
{
    public bool IsVerified(HttpContext context) => RateLimitSetup.TrustedVisitorIp(context, rendererKeyHash) is not null;
}
