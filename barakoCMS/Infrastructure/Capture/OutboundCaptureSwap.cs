using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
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
/// either. <see cref="OutboundCaptureCheck"/> names them, and a scratch run is not started while one is named.
/// </para>
/// <para>
/// A host that registers no file store leaves <see cref="NoFileStore"/> in place, and a scratch scope gets it as any
/// scope does, so the sites that test for it behave as on the host. A seam asked of the root provider, which no
/// scratch scope is, gets the moved registration, so a transient seam a singleton takes resolves as it did.
/// </para>
/// </remarks>
internal static class OutboundCaptureSwap
{
    /// <param name="Service">The service.</param>
    /// <param name="Capturing">Builds the capturing implementation. The flag says the registration it replaced was the core default.</param>
    /// <param name="Default">The type core registers when no module does, which means no provider is configured.</param>
    /// <param name="Sentinel">A registered type that stands for nothing to capture, and is left as it is.</param>
    private sealed record Seam(Type Service, Func<IOutboundCapture, bool, object> Capturing, Type? Default = null, Type? Sentinel = null);

    /// <summary>
    /// Holds the root provider, so a swapped seam can tell it is asked from there and not from a scope. A singleton is
    /// given the provider it is built by, which is the root.
    /// </summary>
    internal sealed class RootOf(IServiceProvider root)
    {
        public bool Is(IServiceProvider provider) => ReferenceEquals(root, provider);
    }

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
        new(typeof(IEmailService), (capture, standsIn) => new CapturingEmailService(capture, standsIn), Default: typeof(MockEmailService)),
        new(typeof(ISmsService), (capture, standsIn) => new CapturingSmsService(capture, standsIn), Default: typeof(MockSmsService)),
        new(typeof(IConnectorSender), (capture, _) => new CapturingConnectorSender(capture)),
        new(typeof(IConnectorFetcher), (capture, _) => new CapturingConnectorSender(capture)),
        new(typeof(IFileStore), (capture, _) => new ScratchFileStore(capture), Sentinel: typeof(NoFileStore)),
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
        services.TryAddSingleton(sp => new OutboundCaptureRegistry(sp.GetService<TimeProvider>()));
        services.TryAddSingleton<RootOf>();

        foreach (var seam in Seams)
        {
            Swap(services, seam);
        }

        AddHttpHandler(services);
    }

    /// <summary>
    /// Puts <see cref="OutboundCaptureHandler"/> in front of every client the HTTP factory builds. A default is applied
    /// before the configuration of a named or typed client whatever the order they were registered in, so it is the
    /// outermost handler of each, unless a host registered a default of its own before this call. A second call adds nothing.
    /// </summary>
    private static void AddHttpHandler(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(OutboundCaptureHandler)))
        {
            return;
        }

        services.AddTransient<OutboundCaptureHandler>();
        services.ConfigureHttpClientDefaults(builder => builder.AddHttpMessageHandler<OutboundCaptureHandler>());
    }

    private static void Swap(IServiceCollection services, Seam seam)
    {
        var index = LastIndex(services, seam.Service);
        if (index < 0 || services[index] is SwapDescriptor)
        {
            return;
        }

        var original = services[index];
        if (original.Lifetime == ServiceLifetime.Singleton
            || (seam.Sentinel is not null && original.ImplementationType == seam.Sentinel)
            || MovedUnderKey(original) is not { } moved)
        {
            return;
        }

        var standsIn = seam.Default is not null && original.ImplementationType?.IsAssignableTo(seam.Default) == true;
        services[index] = new SwapDescriptor(seam.Service, provider => Choose(provider, seam, standsIn), original.Lifetime);
        services.Add(moved);
    }

    private static object Choose(IServiceProvider provider, Seam seam, bool standsInForDefault)
    {
        // The root provider is never a scratch scope, and a scoped capture cannot be asked of it.
        if (provider.GetRequiredService<RootOf>().Is(provider))
        {
            return provider.GetRequiredKeyedService(seam.Service, InnerKey.Instance);
        }

        var capture = provider.GetRequiredService<IOutboundCapture>();

        return capture.Active ? seam.Capturing(capture, standsInForDefault) : provider.GetRequiredKeyedService(seam.Service, InnerKey.Instance);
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
