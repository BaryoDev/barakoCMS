using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace barakoCMS.Infrastructure.Capture;

/// <summary>
/// Puts a capturing implementation in front of each sender, for the scopes of scratch tenants, and leaves every other
/// scope with the registration it had.
/// </summary>
/// <remarks>
/// <para>
/// The last registration of a seam is moved under a private key, as it was written: same type or factory, same
/// lifetime. In its place goes a registration of the same lifetime that asks the scope's <see cref="IOutboundCapture"/>.
/// A scratch scope gets the capturing implementation, built from the capture alone. Any other scope gets the moved
/// registration, resolved from that scope, so a real tenant gets the instance it got before, once for each scope
/// for a scoped seam.
/// </para>
/// <para>
/// What it does not swap: a seam registered as a singleton, which cannot see the scope it is asked from, and a
/// registration made after <c>AddBarakoCMS</c> (the last registration wins, and it is the host's). Nothing throws for
/// either. <see cref="OutboundCaptureCheck"/> names them.
/// </para>
/// </remarks>
internal static class OutboundCaptureSwap
{
    private sealed record Seam(Type Service, Func<IOutboundCapture, object> Capturing);

    /// <summary>The key the registration a swap moved sits under.</summary>
    internal sealed class InnerKey
    {
        public static readonly InnerKey Instance = new();

        public override string ToString() => "outbound-capture-inner";
    }

    /// <summary>The registration a swap puts in place of a seam. A subclass so a second call can tell it from a host's own.</summary>
    internal sealed class SwapDescriptor(Type serviceType, Func<IServiceProvider, object> factory, ServiceLifetime lifetime)
        : ServiceDescriptor(serviceType, factory, lifetime);

    private static readonly Seam[] Seams =
    [
        new(typeof(IEmailService), capture => new CapturingEmailService(capture)),
        new(typeof(ISmsService), capture => new CapturingSmsService(capture)),
        new(typeof(IConnectorSender), capture => new CapturingConnectorSender(capture)),
        new(typeof(IConnectorFetcher), capture => new CapturingConnectorSender(capture)),
        new(typeof(IFileStore), capture => new ScratchFileStore(capture)),
    ];

    /// <summary>The services that stand behind a seam: what <see cref="OutboundCaptureCheck"/> resolves and asks.</summary>
    internal static IReadOnlyList<Type> SeamTypes { get; } = [.. Seams.Select(s => s.Service)];

    /// <summary>
    /// Registers the capture and swaps every seam. Run last in <c>AddBarakoCMS</c>, once every module has registered.
    /// Safe to call again after a registration was added: a seam whose last registration is already a swap is left alone.
    /// </summary>
    public static void Add(IServiceCollection services)
    {
        services.TryAddScoped<IOutboundCapture>(OutboundCapture.For);

        foreach (var seam in Seams)
        {
            Swap(services, seam);
        }
    }

    private static void Swap(IServiceCollection services, Seam seam)
    {
        var index = LastIndex(services, seam.Service);
        if (index < 0 || services[index] is SwapDescriptor)
        {
            return;
        }

        var original = services[index];
        if (original.Lifetime == ServiceLifetime.Singleton || MovedUnderKey(original) is not { } moved)
        {
            return;
        }

        services[index] = new SwapDescriptor(seam.Service, provider => Choose(provider, seam), original.Lifetime);
        services.Add(moved);
    }

    private static object Choose(IServiceProvider provider, Seam seam)
    {
        var capture = provider.GetRequiredService<IOutboundCapture>();

        return capture.Active ? seam.Capturing(capture) : provider.GetRequiredKeyedService(seam.Service, InnerKey.Instance);
    }

    private static int LastIndex(IServiceCollection services, Type serviceType)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (!services[i].IsKeyedService && services[i].ServiceType == serviceType)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The same registration, under <see cref="InnerKey"/>. Null for a registration with no type and no factory.</summary>
    private static ServiceDescriptor? MovedUnderKey(ServiceDescriptor original)
    {
        if (original.ImplementationType is { } type)
        {
            return new ServiceDescriptor(original.ServiceType, InnerKey.Instance, type, original.Lifetime);
        }

        return original.ImplementationFactory is { } factory
            ? new ServiceDescriptor(original.ServiceType, InnerKey.Instance, (provider, _) => factory(provider), original.Lifetime)
            : null;
    }

    /// <summary>
    /// The registrations of <paramref name="serviceType"/> as they were before a swap moved them: the keyed copy stands
    /// where the swap is. For a test that reads what a module registered.
    /// </summary>
    internal static IReadOnlyList<ServiceDescriptor> Registered(IServiceCollection services, Type serviceType)
    {
        var moved = services.LastOrDefault(d => d.IsKeyedService && d.ServiceType == serviceType && Equals(d.ServiceKey, InnerKey.Instance));

        return
        [
            .. services
                .Where(d => !d.IsKeyedService && d.ServiceType == serviceType)
                .Select(d => d is SwapDescriptor && moved is not null ? Unkeyed(moved) : d),
        ];
    }

    private static ServiceDescriptor Unkeyed(ServiceDescriptor keyed) =>
        keyed.KeyedImplementationType is { } type
            ? new ServiceDescriptor(keyed.ServiceType, type, keyed.Lifetime)
            : new ServiceDescriptor(keyed.ServiceType, provider => keyed.KeyedImplementationFactory!(provider, InnerKey.Instance), keyed.Lifetime);
}
