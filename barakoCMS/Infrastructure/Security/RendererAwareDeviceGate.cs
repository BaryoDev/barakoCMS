using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Microsoft.AspNetCore.Http;

namespace barakoCMS.Infrastructure.Security;

/// <summary>
/// The device gate every sign-in goes through, judging a renderer's visitor as that visitor's own
/// device and never as the renderer's connection.
/// </summary>
/// <remarks>
/// <para>
/// The connection the CMS sees on a request from a renderer is the renderer's. Trusting it, or
/// matching a device against rows recorded for it, would let one visitor's sign-in vouch for every
/// visitor of that renderer. So when the request carries the renderer key:
/// </para>
/// <list type="bullet">
/// <item>with one valid visitor address (<see cref="RateLimitSetup.TrustedVisitorIp"/>, the check the
/// auth rate limit uses), the device is the one the call site read with its address replaced by the
/// visitor's, for the password check and for recording trust, so a visitor's own device is judged and
/// remembered and a row recorded for the renderer's address never matches;</item>
/// <item>with no valid visitor address, nothing is trusted and the password check sees a device that
/// matches nothing stored, so a renderer that names no visitor never gets a device accepted.</item>
/// </list>
/// <para>
/// A request without the key is a direct request whatever headers it carries, and is judged as the
/// call site read it. The rule is here and not at each call site so a new sign-in path cannot forget
/// it. It wraps whatever gate a module registered, once all modules have registered.
/// </para>
/// </remarks>
internal sealed class RendererAwareDeviceGate(
    IDeviceGate inner, IHttpContextAccessor http, RendererRequests renderer) : IDeviceGate
{
    internal const string InnerKey = "barako.device-gate.inner";

    /// <summary>The address a device gets when a renderer named no visitor. It is not an address, so no stored row has it.</summary>
    internal const string NoVisitorAddress = "renderer-no-visitor";

    public Task<IReadOnlyList<Claim>> TrustOnOtpAsync(User user, DeviceContext device, CancellationToken ct) =>
        Judged(device) is { } judged
            ? inner.TrustOnOtpAsync(user, judged, ct)
            : Task.FromResult<IReadOnlyList<Claim>>([]);

    public Task<DeviceGateResult> EvaluatePasswordAsync(User user, DeviceContext device, CancellationToken ct) =>
        inner.EvaluatePasswordAsync(user, Judged(device) ?? Unmatched(), ct);

    /// <summary>
    /// The device to judge and remember, or null when none may be remembered: a request from a
    /// renderer that named no visitor.
    /// </summary>
    private DeviceContext? Judged(DeviceContext device)
    {
        if (http.HttpContext is not { } context || !renderer.HasKey(context))
        {
            return device;
        }

        return renderer.VisitorIp(context) is { } visitor ? device with { IpAddress = visitor } : null;
    }

    /// <summary>A device no stored trust can match: no address, no client id, and a random one in its place.</summary>
    private static DeviceContext Unmatched() =>
        new(string.Empty, NoVisitorAddress, Guid.NewGuid().ToString("N"), DeviceContext.UnknownDevice);

    /// <summary>
    /// Puts this in front of the gate registered last, a module's or the default, so it is the one
    /// every caller resolves. It keeps the lifetime that gate had, since a gate that is a singleton
    /// must not be held by something shorter lived, and this holds only singletons of its own.
    /// </summary>
    internal static void Add(IServiceCollection services)
    {
        if (services.Any(d => d.IsKeyedService && d.ServiceType == typeof(IDeviceGate) && Equals(d.ServiceKey, InnerKey)))
        {
            return;
        }

        services.AddSingleton(sp => new RendererRequests(RateLimitSetup.RendererKeyHashOf(sp.GetRequiredService<IConfiguration>())));
        services.AddSingleton<IHostedService, RendererDeviceGateBackstop>();

        var registered = services.Last(d => d.ServiceType == typeof(IDeviceGate) && !d.IsKeyedService);
        services.Remove(registered);
        services.Add(Keyed(registered));
        services.Add(new ServiceDescriptor(
            typeof(IDeviceGate),
            sp => new RendererAwareDeviceGate(
                sp.GetRequiredKeyedService<IDeviceGate>(InnerKey),
                sp.GetRequiredService<IHttpContextAccessor>(),
                sp.GetRequiredService<RendererRequests>()),
            registered.Lifetime));
    }

    private static ServiceDescriptor Keyed(ServiceDescriptor d) => d switch
    {
        { ImplementationType: { } type } => new(typeof(IDeviceGate), InnerKey, type, d.Lifetime),
        { ImplementationInstance: { } instance } => new(typeof(IDeviceGate), InnerKey, instance),
        _ => new(typeof(IDeviceGate), InnerKey, (sp, _) => d.ImplementationFactory!(sp), d.Lifetime),
    };
}

/// <summary>What the gate and the rate limiter ask of a request, by the rate limiter's own checks.</summary>
/// <param name="rendererKeyHash">The hash of <c>RateLimiting:Renderer:Key</c>, or null when none is set.</param>
internal sealed class RendererRequests(byte[]? rendererKeyHash)
{
    public bool IsConfigured => rendererKeyHash is not null;

    /// <summary>The request carries the renderer key, compared in constant time.</summary>
    public bool HasKey(HttpContext context) => RateLimitSetup.HasRendererKey(context, rendererKeyHash);

    /// <summary>The one valid visitor address a request with the key names, or null.</summary>
    public string? VisitorIp(HttpContext context) => RateLimitSetup.TrustedVisitorIp(context, rendererKeyHash);
}

/// <summary>
/// Stops the host from starting when a renderer key is set and the device gate a sign-in resolves is
/// not <see cref="RendererAwareDeviceGate"/>. A host or module that registers its own gate after
/// <c>AddBarakoCMS</c> replaces it, and sign-ins through a renderer would then be judged by the
/// renderer's address without anything saying so.
/// </summary>
internal sealed class RendererDeviceGateBackstop(IServiceProvider services, RendererRequests renderer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!renderer.IsConfigured)
        {
            return Task.CompletedTask;
        }

        using var scope = services.CreateScope();
        if (scope.ServiceProvider.GetRequiredService<IDeviceGate>() is not RendererAwareDeviceGate)
        {
            throw new InvalidOperationException(
                "RateLimiting:Renderer:Key is set, but the IDeviceGate that sign-in resolves is not the one barakoCMS "
              + "wraps for renderers. Something registered IDeviceGate after AddBarakoCMS. Register a device gate "
              + "before AddBarakoCMS or in a module, so it is wrapped, or the renderer's address is trusted as a device.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
