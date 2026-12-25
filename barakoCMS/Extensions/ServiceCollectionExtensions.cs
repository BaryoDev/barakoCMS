using Serilog;
using FastEndpoints;
using FastEndpoints.Swagger;
using FastEndpoints.Security;
using Marten;
using Prometheus;
using Marten.Events.Projections;
using Marten.Events.Daemon;
using Weasel.Core;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Features.Workflows;
using barakoCMS.Models;
using barakoCMS.Modules;
using barakoCMS.Repository;
using System.Threading.RateLimiting;
using barakoCMS.Infrastructure.Http;
using barakoCMS.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using JasperFx.Events;
using JasperFx.Core;

namespace barakoCMS.Extensions;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddBarakoCMS(this IServiceCollection services, IConfiguration configuration)
        => services.AddBarakoCMS(configuration, configureModules: null);

    /// <summary>
    /// Registers barakoCMS core plus any optional feature modules. Modules are purely additive:
    /// with no modules this behaves exactly like the core-only overload. Each module can contribute
    /// services, Marten document types, endpoints (from its own assembly), and seed data.
    /// </summary>
    /// <remarks>
    /// Modules come from two places: the callback, and discovery over the dependency context, which
    /// runs after the callback unless <see cref="BarakoModuleBuilder.Discover"/> is off. Which of
    /// them run is then decided by <c>BarakoCMS:Modules:Enabled</c>; see <see cref="ModuleEnablement"/>.
    /// </remarks>
    public static IServiceCollection AddBarakoCMS(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<BarakoModuleBuilder>? configureModules)
    {
        AddStartupGuards(services, configuration);

        var (seen, enabled, modules, unloadable, unmarked) = AddModules(services, configuration, configureModules);

        AddModuleEndpoints(services, seen, enabled, modules, unloadable, unmarked);

        AddJobQueue(services);

        AddRequestLimits(services);
        AddOpenApiDocument(services, configuration);

        AddHealthProbes(services, configuration);

        // Registers nothing unless Tracing:Otlp:Endpoint is set.
        barakoCMS.Infrastructure.Tracing.TracingSetup.Add(services, configuration);

        AddJwtAndApiKeyAuth(services, configuration);

        AddHstsAndCors(services, configuration);
        AddPermissionResolution(services);
        AddSecurityServices(services);
        AddCaches(services);

        AddContentStore(services, configuration, modules);
        TenantDocumentServices.Add(services, configuration);

        AddOutboundHttp(services, configuration);

        AddContentServices(services);

        AddErasureAndPolicyChecks(services, configuration);
        AddOtpAndEmailVerification(services, configuration);

        AddSecretProtection(services);
        AddConnectorServices(services);

        AddWorkflowRunner(services);

        AddContentEvents(services);
        AddRetentionServices(services);
        AddMfaAndDeviceTrust(services);
        AddTenancyAndConfiguration(services, configuration);

        AddWorkflowActions(services);

        AddWorkflowTooling(services);
        AddValidationAndMonitoring(services);
        AddConfigEngine(services);

        AddGlobalProcessors(services);

        AddBackgroundServices(services, configuration);

        AddForwardedHeaders(services, configuration);

        AddRateLimiting(services, configuration);

        AddHealthChecksDashboard(configuration);

        LegacyEmailKeyCheck.WarnIfIgnored(services, configuration);
        KubernetesModuleCheck.WarnIfMissing(services, configuration);
        AddOutboundCapture(services);

        return services;
    }

    /// <summary>Runs last in <c>AddBarakoCMS</c>, so the swap wraps the registration each module and core left for these seams.</summary>
    private static void AddOutboundCapture(IServiceCollection services)
    {
        barakoCMS.Infrastructure.Capture.OutboundCaptureSwap.Add(services);
        services.AddSingleton<barakoCMS.Infrastructure.Capture.OutboundCaptureCheck>();
        services.AddHostedService<barakoCMS.Infrastructure.Capture.OutboundCaptureCheckService>();
    }

    private static void AddStartupGuards(IServiceCollection services, IConfiguration configuration)
    {
        ValidateStartupGuards(services, configuration);

        // A host that never calls ApplyMartenSchemaAsync, such as one built from docs/delivering-a-client-project.md,
        // still has its database role checked as it starts. The schema apply runs the check first
        // when it is called, and this skips then.
        services.AddSingleton<barakoCMS.Infrastructure.Security.DatabaseRoleGuardKey>();
        services.AddSingleton<IHostedService, barakoCMS.Infrastructure.Security.DatabaseRoleBackstop>();
    }

    /// <summary>
    /// Runs before anything is registered, so a host that must not start never gets as far as the
    /// database. See <see cref="barakoCMS.Infrastructure.Security.HostFilteringGuard"/> and
    /// <see cref="barakoCMS.Infrastructure.Security.InitialAdminGuard"/> and
    /// <see cref="barakoCMS.Infrastructure.Security.DatabasePasswordGuard"/>.
    /// </summary>
    internal static void ValidateStartupGuards(IServiceCollection services, IConfiguration configuration)
    {
        var developmentHost = barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services);
        barakoCMS.Infrastructure.Security.HostFilteringGuard.Validate(
            configuration, developmentHost, message => Log.Warning("{OpenHostFiltering}", message));
        barakoCMS.Infrastructure.Security.InitialAdminGuard.Validate(
            configuration["InitialAdmin:Username"], configuration["InitialAdmin:Password"], developmentHost);
        barakoCMS.Infrastructure.Security.DatabasePasswordGuard.Validate(
            ResolvedConnectionStringOrNull(configuration, developmentHost), developmentHost);
    }

    /// <summary>
    /// The connection string the app will use, or null when there is none or it cannot be read. The
    /// real resolve runs later and reports those cases itself, so the guard stays out of their way.
    /// </summary>
    private static string? ResolvedConnectionStringOrNull(IConfiguration configuration, bool isDevelopment)
    {
        try
        {
            return ResolveConnectionString(configuration, isDevelopment);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static void AddCommitListeners(StoreOptions options, IServiceProvider sp)
    {
        // The delivery response cache evicts by tag when a commit changes what a read was built from.
        // Only when it is on, so a deployment that leaves it off pays nothing on its commits.
        // Added first: listeners run in this order, and a client told of a change must not get the old page.
        if (sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<barakoCMS.Infrastructure.Caching.DeliveryResponseCacheOptions>>().Value.Enabled)
        {
            options.Listeners.Add(new barakoCMS.Infrastructure.Caching.DeliveryResponseCacheListener(
                sp.GetRequiredService<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore>(),
                sp.GetRequiredService<ILogger<barakoCMS.Infrastructure.Caching.DeliveryResponseCacheListener>>()));
        }

        // The public event stream learns about content changes after the session that wrote
        // them commits, on this instance. See ContentChangeListener for why it is not a
        // projection.
        options.Listeners.Add(new barakoCMS.Features.Public.Events.ContentChangeListener(
            sp.GetRequiredService<barakoCMS.Features.Public.Events.ContentChangeBroadcaster>(),
            sp.GetRequiredService<ILogger<barakoCMS.Features.Public.Events.ContentChangeListener>>(),
            sp.GetRequiredService<barakoCMS.Features.Public.Events.ContentChangeBus>()));

        AddRealtimeListeners(options, sp);

        // A purge for the CDN, for a tenant that turned it on, whether or not the response cache is on.
        // It only writes a row after the commit. The sender makes the call.
        options.Listeners.Add(new barakoCMS.Infrastructure.Caching.Purge.CdnPurgeListener(
            sp.GetRequiredService<barakoCMS.Infrastructure.Caching.Purge.CdnPurgeGate>(),
            sp.GetRequiredService<barakoCMS.Infrastructure.Caching.Purge.CdnPurgeSignal>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILogger<barakoCMS.Infrastructure.Caching.Purge.CdnPurgeListener>>()));

        // The private site check forgets its cached answer when a site entry is written.
        options.Listeners.Add(new barakoCMS.Infrastructure.Multitenancy.PrivateSiteCacheListener(
            sp.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.PrivateSiteCache>()));

        // An entry's search signature is written in the transaction that saves it, where the tables are there.
        options.Listeners.Add(new barakoCMS.Infrastructure.Search.SearchSignatureListener());
    }

    /// <summary>
    /// Correlation, cause and the event envelope (branch, node, origin sequence; core item 1).
    /// </summary>
    private static void ConfigureEventEnvelope(StoreOptions options, IConfiguration configuration)
    {
        options.Events.MetadataConfig.CorrelationIdEnabled = true;
        options.Events.MetadataConfig.CausationIdEnabled = true;
        options.Events.MetadataConfig.HeadersEnabled = true;

        // migrations/5.6.1/event-tenant-timestamp-index.sql adds this index outside Marten, which has
        // no way to declare an extra index on mt_events. Without this, db-assert reports it as extra
        // and a CreateOrUpdate start or db-apply would drop it.
        options.Events.IgnoreIndex("mt_events_idx_tenant_timestamp");

        barakoCMS.Infrastructure.Envelope.EventEnvelopeContext.SetNode(options,
            Guid.TryParse(configuration[barakoCMS.Infrastructure.Envelope.EventEnvelopeContext.NodeIdKey], out var node)
                ? node
                : Guid.Empty);
        options.Listeners.Add(new barakoCMS.Infrastructure.Envelope.EventEnvelopeListener());
    }

    private static (IReadOnlyList<IBarakoModule> Seen, IReadOnlyList<IBarakoModule> Enabled, IReadOnlyList<IBarakoModule> Ordered, IReadOnlyList<UnloadableModuleAssembly> Unloadable, IReadOnlyList<System.Reflection.Assembly> Unmarked) AddModules(
        IServiceCollection services,
        IConfiguration configuration,
        Action<BarakoModuleBuilder>? configureModules)
    {
        // Collect modules first, so their endpoint assemblies and Marten config are available when
        // we wire up FastEndpoints and Marten below. Configuration sets the discovery default and
        // the callback can override it, so a host that wants only its explicit list says so in code.
        var moduleBuilder = new BarakoModuleBuilder
        {
            Discover = configuration.GetValue(ModuleEnablement.DiscoverKey, true),
        };
        configureModules?.Invoke(moduleBuilder);
        if (moduleBuilder.Discover)
            moduleBuilder.DiscoverFrom();

        WarnAboutLibraries(moduleBuilder);

        var seen = moduleBuilder.Modules;
        var enabledNames = ModuleEnablement.ReadEnabled(configuration);
        IReadOnlyList<IBarakoModule> enabled;
        if (enabledNames is null)
        {
            // Unset keeps today's behaviour: everything runs. Warned once per boot, and only when
            // there is something the list would decide; a core-only host has nothing to switch off.
            enabled = seen;
            if (seen.Count > 0)
            {
                Log.Warning(ModuleEnablement.UnsetWarning,
                    string.Join(", ", seen.Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal)));
            }
        }
        else
        {
            enabled = ModuleEnablement.Apply(seen, enabledNames, moduleBuilder.Skipped, moduleBuilder.Unmarked);
        }

        // Every module seen and whether it runs, for GET /api/modules. The IBarakoModule singletons
        // below hold only the ones that run, so "off" and "not installed" would otherwise look alike.
        services.AddSingleton(ModuleCatalogue.Of(
            seen, enabled, message => Log.Warning("{Message}", message), barakoCMS.Core.Validation.FieldTypeRegistry.CanonicalName));

        // Filled by the schema preflight at boot; empty until then, which the endpoint reports as
        // unknown rather than guessing.
        services.AddSingleton<ModuleSchemaReport>();

        // Sorted before anything runs, so DI registration, schema and seeding all see the same
        // order and a module that must configure after another actually does. Independent modules
        // keep their declared order.
        var modules = ModuleOrder.Sort(enabled);

        // Contract compatibility, checked before anything is registered. A module that states a
        // version core cannot honour is refused here rather than allowed to half-configure and fail
        // somewhere that does not name it. Discovered modules go through the same check as added
        // ones, and only the enabled ones are checked: a module switched off cannot fail anything.
        ModuleContractCheck.Enforce(modules);

        var actionRegistry = new barakoCMS.Features.Workflows.ModuleWorkflowActionRegistry();
        var waitRegistry = new barakoCMS.Features.Workflows.ModuleWorkflowWaitRegistry();
        var tileSourceRegistry = new barakoCMS.Features.Screens.ModuleScreenTileSourceRegistry();
        var configTestRegistry = new barakoCMS.Features.Config.Test.ModuleConfigTestRegistry();
        services.AddSingleton(configTestRegistry.Kinds);
        var dataStepRegistry = AddDataStepKinds(services);
        foreach (var module in modules)
        {
            RegisterModule(services, configuration, module, actionRegistry, waitRegistry, tileSourceRegistry, configTestRegistry, dataStepRegistry);
        }

        return (seen, enabled, modules, moduleBuilder.Skipped, moduleBuilder.Unmarked);
    }

    /// <summary>The one set of data step kinds modules add, which the package plan and install read.</summary>
    private static barakoCMS.Features.Config.Packages.ModuleDataStepRegistry AddDataStepKinds(IServiceCollection services)
    {
        var registry = new barakoCMS.Features.Config.Packages.ModuleDataStepRegistry();
        services.AddSingleton(registry.Kinds);
        return registry;
    }

    /// <summary>One module's services, then the workflow actions it adds under its own name.</summary>
    private static void RegisterModule(
        IServiceCollection services,
        IConfiguration configuration,
        IBarakoModule module,
        barakoCMS.Features.Workflows.ModuleWorkflowActionRegistry actionRegistry,
        barakoCMS.Features.Workflows.ModuleWorkflowWaitRegistry waitRegistry,
        barakoCMS.Features.Screens.ModuleScreenTileSourceRegistry tileSourceRegistry,
        barakoCMS.Features.Config.Test.ModuleConfigTestRegistry configTestRegistry,
        barakoCMS.Features.Config.Packages.ModuleDataStepRegistry dataStepRegistry)
    {
        // Keep the instance discoverable at runtime (used by the seed runner).
        services.AddSingleton<IBarakoModule>(module);
        var before = SealedCoreServices.Snapshot(services);
        module.ConfigureServices(services, ModuleConfiguration(configuration, module));
        SealedCoreServices.WarnAbout(module, services, before);
        AddWorkflowActions(module, actionRegistry.For(services, module));
        AddWorkflowWaits(module, waitRegistry.For(services, module));
        AddScreenTileSources(module, tileSourceRegistry.For(services, module));
        module.ConfigureConfigTests(configTestRegistry.For(module));
        module.ConfigureDataSteps(dataStepRegistry.For(module));
    }

    private static void AddScreenTileSources(IBarakoModule module, IModuleScreenTileSources sources)
    {
        try
        {
            module.ConfigureScreenTileSources(sources);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
        {
            throw new InvalidOperationException(
                $"Module '{module.Name}' cannot be registered: a dashboard tile source type cannot load. {ex.Message} "
                + "Update the package to a version built for this barakoCMS.",
                ex);
        }
    }

    private static void AddWorkflowWaits(IBarakoModule module, IModuleWorkflowWaits waits)
    {
        try
        {
            module.ConfigureWorkflowWaits(waits);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
        {
            throw new InvalidOperationException(
                $"Module '{module.Name}' cannot be registered: a workflow wait trigger type cannot load. {ex.Message} "
                + "Update the package to a version built for this barakoCMS.",
                ex);
        }
    }

    // An action type in another assembly than the module's, a shared library for one, does not
    // show in the module assembly's own types, so it fails here, when the module names it.
    private static void AddWorkflowActions(IBarakoModule module, IModuleWorkflowActions actions)
    {
        try
        {
            module.ConfigureWorkflowActions(actions);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
        {
            var action = ex is TypeLoadException { TypeName: { Length: > 0 } name }
                ? $"the workflow action type {name}"
                : "a workflow action type";
            throw new InvalidOperationException(
                $"Module '{module.Name}' cannot be registered: {action} cannot load. {ex.Message} "
                + "Update the package to a version built for this barakoCMS.",
                ex);
        }
    }

    /// <summary>
    /// Whether FastEndpoints may scan <paramref name="assembly"/>. A module assembly with a type
    /// that cannot load is skipped with a warning, the same assemblies module discovery skips,
    /// because the scan calls <c>GetTypes</c> and one failure there stops the host (#1010).
    /// </summary>
    /// <remarks>
    /// FastEndpoints applies this before its own exclusions, so it sees every loaded assembly.
    /// Only those referencing core or the contract are probed, and only one that defines a module
    /// is skipped. Core, the host's own assembly and any library that defines no module are
    /// scanned as before, so a broken type in them still stops the host: that is a build to fix,
    /// not a module to leave out.
    /// </remarks>
    internal static bool LoadsOrIsSkipped(System.Reflection.Assembly assembly)
    {
        if (assembly.IsDynamic
            || assembly == typeof(ServiceCollectionExtensions).Assembly
            || assembly == System.Reflection.Assembly.GetEntryAssembly()
            || !assembly.GetReferencedAssemblies().Any(r => r.Name is "barakoCMS" or "BarakoCMS.Abstractions")
            || BarakoModuleBuilder.TryLoadTypes(assembly, out var loaded, out var missing)
            || !BarakoModuleBuilder.DefinesModule(assembly, loaded))
        {
            return true;
        }

        WarnUnloadable(assembly, missing);
        return false;
    }

    /// <summary>The libraries discovery could not load, then the unmarked contract-only ones.</summary>
    private static void WarnAboutLibraries(BarakoModuleBuilder moduleBuilder)
    {
        foreach (var skipped in moduleBuilder.Skipped)
            WarnUnloadable(skipped.Assembly, skipped.Missing);

        WarnUnmarked(moduleBuilder.Unmarked);
    }

    /// <summary>
    /// One warning per library that holds a module, references only the contract package and does
    /// not carry <see cref="BarakoModuleAssemblyAttribute"/>. Discovery leaves it out as of 6.0.0.
    /// </summary>
    internal static void WarnUnmarked(IEnumerable<System.Reflection.Assembly> assemblies)
    {
        foreach (var assembly in assemblies)
        {
            var name = assembly.GetName();
            Log.Warning(
                "Skipping {Assembly} {Version}: it references only BarakoCMS.Abstractions and does not carry "
                + "[assembly: BarakoModuleAssembly], so no module in it is registered and none of its "
                + "endpoints are mapped. Add the attribute to load it.{Advice}",
                name.Name, name.Version, ModuleContractCheck.SkippedAdvice(assembly));
        }
    }

    internal static void WarnUnloadable(System.Reflection.Assembly assembly, IReadOnlyList<string> missing)
    {
        var name = assembly.GetName();
        Log.Warning(
            "Skipping {Assembly} {Version}: it names or holds types this barakoCMS {CoreVersion} cannot load ({Missing}). "
            + "No module in it is registered and none of its endpoints are mapped. Update the package to a "
            + "version built for this barakoCMS.{Advice}",
            name.Name, name.Version, typeof(ServiceCollectionExtensions).Assembly.GetName().Version,
            string.Join("; ", missing), ModuleContractCheck.SkippedAdvice(assembly));
    }

    private static void AddModuleEndpoints(
        IServiceCollection services,
        IReadOnlyList<IBarakoModule> seen,
        IReadOnlyList<IBarakoModule> enabled,
        IReadOnlyList<IBarakoModule> modules,
        IReadOnlyList<UnloadableModuleAssembly> unloadable,
        IReadOnlyList<System.Reflection.Assembly> unmarked)
    {
        // FastEndpoints scans the entry (host) assembly by default; add each module's assembly so
        // endpoints shipped inside a module DLL are discovered too. DisableAutoDiscovery stays false,
        // so this augments rather than replaces the host scan.
        var moduleAssemblies = modules
            .SelectMany(m => m.EndpointAssemblies)
            .Distinct()
            .ToArray();

        // Auto discovery also scans every other loaded assembly, which includes the module
        // assemblies the enabled list switched off. Their endpoints would be mapped with none of
        // their services registered, and the host fails at startup resolving them. Those
        // assemblies are excluded by type, so validators and processors in them stay out too. An
        // assembly an enabled module also claims, core and the host's own assembly are never
        // excluded.
        var switchedOff = seen
            .Except(enabled)
            .SelectMany(m => m.EndpointAssemblies)
            .Except(moduleAssemblies)
            .Where(a => a != typeof(ServiceCollectionExtensions).Assembly && a != System.Reflection.Assembly.GetEntryAssembly())
            .ToHashSet();

        // Discovery loaded the unmarked ones to look at them, so auto discovery would find them in
        // the AppDomain and map endpoints whose module registered none of its services.
        var skippedByDiscovery = unloadable.Select(u => u.Assembly).Concat(unmarked).ToHashSet();
        TenantDocumentServices.AddSkipped(services, unloadable, unmarked);

        services.AddFastEndpoints(o =>
        {
            if (moduleAssemblies.Length > 0)
                o.Assemblies = moduleAssemblies;
            if (switchedOff.Count > 0)
                o.Filter = type => !switchedOff.Contains(type.Assembly);
            // Discovery already warned about the ones it skipped, so they are left out unasked.
            o.AssemblyFilter = a => !skippedByDiscovery.Contains(a) && LoadsOrIsSkipped(a);
        });
    }

    /// <summary>
    /// Makes this host's internal registry-bound collectors resolvable from one place. Production
    /// publishes to prometheus-net's default registry. <see cref="UseIsolatedMetricsRegistry"/>
    /// swaps in a registry of the host's own, in either call order.
    /// </summary>
    private static void AddHostMetrics(IServiceCollection services)
    {
        services.TryAddSingleton(_ => barakoCMS.Infrastructure.Observability.HostMetrics.Default());
        services.TryAddSingleton<IMetricFactory>(
            sp => sp.GetRequiredService<barakoCMS.Infrastructure.Observability.HostMetrics>().Factory);
        services.TryAddSingleton(sp => new barakoCMS.Features.Workflows.WorkflowMetrics(sp.GetRequiredService<IMetricFactory>()));
        services.TryAddSingleton(sp => new barakoCMS.Infrastructure.Jobs.JobMetrics(sp.GetRequiredService<IMetricFactory>()));
        services.TryAddSingleton(sp => new barakoCMS.Infrastructure.Multitenancy.ScratchMetrics(sp.GetRequiredService<IMetricFactory>()));
    }

    /// <summary>
    /// For a test factory only. Gives the host a metrics registry of its own, with its own runtime,
    /// process, event counter and meter collectors, stopped when the host is disposed. Two hosts in
    /// one process then no longer write to the same series.
    /// </summary>
    /// <remarks>
    /// The Meter and EventCounter listeners are process wide, so with two hosts alive each isolated
    /// registry also shows the other host's System.Diagnostics Meter series. The series this
    /// library writes itself (requests, workflows, jobs, API keys, mail) stay on their own host.
    ///
    /// Production does not call this: a host that does not keeps prometheus-net's default registry
    /// and the same series it always had.
    /// </remarks>
    public static IServiceCollection UseIsolatedMetricsRegistry(this IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(_ => barakoCMS.Infrastructure.Observability.HostMetrics.Isolated()));
        return services;
    }

    private static void AddJobQueue(IServiceCollection services)
    {
        // The job queue counts to the host's metrics, so they are registered first.
        AddHostMetrics(services);

        // The job queue. The storage provider is a singleton that reaches the request's scoped
        // session through IHttpContextAccessor, which is what makes an enqueue commit with the
        // request; see MartenJobStorageProvider and docs/background-jobs.md.
        //
        // Read from the container's IConfiguration when first resolved, which UseBarakoCMS does
        // before the workers start, rather than from the configuration handed in here. The two are
        // the same object in production. Under WebApplicationFactory they are not yet: settings a
        // test host adds arrive after this method has run, and an eager read here would pin the
        // production defaults on every test host.
        services.AddSingleton(sp =>
        {
            var options = barakoCMS.Infrastructure.Jobs.JobOptions.FromConfiguration(
                sp.GetRequiredService<IConfiguration>());
            options.Validate();
            return options;
        });
        services.AddHttpContextAccessor();
        services.AddSingleton<barakoCMS.Infrastructure.Jobs.JobStorageGate>();
        services.AddJobQueues<barakoCMS.Models.JobRecord, barakoCMS.Infrastructure.Jobs.MartenJobStorageProvider>();
    }

    internal static void AddRequestLimits(IServiceCollection services)
    {
        // Request body size limit (defends against large-payload memory pressure / DoS on the
        // arbitrary-JSON content endpoints). Configurable via RequestLimits:MaxBodyBytes; default 10 MB.
        // It is the one body size setting: Kestrel's limit and the multipart form limit both read it.
        // Read when the options are first built, not at registration, so a setting a test host or the
        // environment adds after this method has run still counts.
        services.AddOptions<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>()
            .Configure<IConfiguration>((o, root) =>
            {
                o.Limits.MaxRequestBodySize = MaxBodyBytesOf(root);
                // "Server: Kestrel" tells a scanner what it is talking to and tells a client nothing.
                o.AddServerHeader = false;
                ApplyKestrelLimits(o.Limits, root.GetSection("Kestrel:Limits"));
            });
        services.AddOptions<Microsoft.AspNetCore.Http.Features.FormOptions>()
            .Configure<IConfiguration>((o, root) => o.MultipartBodyLengthLimit = MaxBodyBytesOf(root));
    }

    private static long MaxBodyBytesOf(IConfiguration configuration)
    {
        var bytes = configuration.GetValue<long?>("RequestLimits:MaxBodyBytes") ?? 10L * 1024 * 1024;
        if (bytes <= 0)
        {
            throw new InvalidOperationException("RequestLimits:MaxBodyBytes must be a positive number.");
        }

        return bytes;
    }

    /// <summary>
    /// Sets the limits Kestrel starts with: the request headers timeout, the header size and count,
    /// the keep-alive timeout, the two connection caps and the minimum request body data rate. The
    /// framework's own values stand for everything else, among them the minimum response data rate,
    /// the request line size and the HTTP/2 limits. <c>Kestrel:Limits:*</c> overrides each of these
    /// (the host does not bind that section by itself, this method does), and the two data rates
    /// are read from <c>:BytesPerSecond</c> and <c>:GracePeriod</c> because the configuration binder
    /// cannot build a <see cref="Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate"/>.
    /// <c>RequestLimits:MaxBodyBytes</c> is the one body size setting, so
    /// <c>Kestrel:Limits:MaxRequestBodySize</c> is refused. See docs/deploy-in-production.md.
    /// </summary>
    /// <exception cref="InvalidOperationException"><c>Kestrel:Limits:MaxRequestBodySize</c> is set.</exception>
    internal static void ApplyKestrelLimits(
        Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerLimits limits, IConfiguration section)
    {
        // Two keys for one limit would let the one bound last win for Kestrel while the multipart
        // form limit kept the other. An empty value is refused too, since it binds to no limit at all.
        if (section.GetSection("MaxRequestBodySize").Exists())
        {
            throw new InvalidOperationException(
                "Kestrel:Limits:MaxRequestBodySize is not supported. Set RequestLimits:MaxBodyBytes, "
                + "which sets the request body limit and the multipart form limit together.");
        }

        // A client that opens a connection and dribbles its headers holds a slot until this runs out.
        limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
        // The framework values, now written down.
        limits.MaxRequestHeadersTotalSize = 32 * 1024;
        limits.MaxRequestHeaderCount = 100;
        // Longer than the 120 second idle timeout a reverse proxy usually has, so the proxy closes an
        // idle connection first and never reuses one Kestrel has just closed.
        limits.KeepAliveTimeout = TimeSpan.FromSeconds(130);
        // One node behind a proxy holds roughly one connection per proxy worker and active client, a
        // few hundred in normal use. 10000 is far above that and still stops a connection flood from
        // exhausting file descriptors. Upgraded connections (WebSockets) are held open for a long
        // time, so their bound is lower.
        limits.MaxConcurrentConnections = 10_000;
        limits.MaxConcurrentUpgradedConnections = 1_000;
        // The framework value (240 bytes per second, 5 second grace), now explicit.
        limits.MinRequestBodyDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(
            bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));

        BindKestrelLimits(limits, section);

        limits.MinRequestBodyDataRate = DataRateFrom(section.GetSection("MinRequestBodyDataRate"), limits.MinRequestBodyDataRate);
        limits.MinResponseDataRate = DataRateFrom(section.GetSection("MinResponseDataRate"), limits.MinResponseDataRate);
    }

    /// <summary>
    /// Binds <c>Kestrel:Limits:*</c> over the defaults and keeps a blank or non-positive value from
    /// removing a limit. A blank value is skipped like a key that is left out, so a blank connection
    /// cap keeps its default (the binder would read it as no cap). A cap or timeout of zero or less, or a timeout Kestrel reads as none, is refused with a message naming the key. There is
    /// no way to ask for no cap other than a very large number such as 9223372036854775807.
    /// </summary>
    private static void BindKestrelLimits(
        Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerLimits limits, IConfiguration section)
    {
        // A blank value is the same as a key that is left out, so it never reaches the binder.
        var set = new ConfigurationBuilder()
            .AddInMemoryCollection(section.AsEnumerable(makePathsRelative: true)
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value)))
            .Build();

        // Bind each leaf key alone on a scratch copy, nested ones such as Http2:* included, so a bad
        // value names its full key. The value itself is left out of the message.
        foreach (var child in set.AsEnumerable(makePathsRelative: true))
        {
            if (child.Value is null || child.Key.Contains("DataRate:", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?> { [child.Key] = child.Value })
                    .Build()
                    .Bind(new Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerLimits());
            }
            catch (Exception)
            {
                throw new InvalidOperationException(
                    $"Kestrel:Limits:{child.Key} is not valid. It must be a positive number or a positive time span (hh:mm:ss).");
            }
        }

        set.Bind(limits);

        RefuseNonPositive(limits.MaxConcurrentConnections, "MaxConcurrentConnections", "number");
        RefuseNonPositive(limits.MaxConcurrentUpgradedConnections, "MaxConcurrentUpgradedConnections", "number");
        // Kestrel reads -00:00:00.001 (Timeout.InfiniteTimeSpan) as no timeout and stores MaxValue.
        RefuseNonPositive(limits.RequestHeadersTimeout > TimeSpan.Zero && limits.RequestHeadersTimeout != TimeSpan.MaxValue, "RequestHeadersTimeout", "time span");
        RefuseNonPositive(limits.KeepAliveTimeout > TimeSpan.Zero && limits.KeepAliveTimeout != TimeSpan.MaxValue, "KeepAliveTimeout", "time span");
    }

    private static void RefuseNonPositive(long? value, string key, string kind) =>
        RefuseNonPositive(value is null or > 0, key, kind);

    private static void RefuseNonPositive(bool positive, string key, string kind)
    {
        if (!positive)
        {
            throw new InvalidOperationException($"Kestrel:Limits:{key} must be a positive {kind}.");
        }
    }

    /// <summary>
    /// The rate the section names, a key it leaves out keeping the value of <paramref name="current"/>.
    /// The binder leaves a rate untouched, so without this the section would be ignored.
    /// </summary>
    private static Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate? DataRateFrom(
        IConfigurationSection rate, Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate? current)
    {
        if (!rate.Exists())
        {
            return current;
        }

        var bytesPerSecond = rate.GetValue<double?>("BytesPerSecond") ?? current?.BytesPerSecond ?? 240;
        var gracePeriod = rate.GetValue<TimeSpan?>("GracePeriod") ?? current?.GracePeriod ?? TimeSpan.FromSeconds(5);
        // Zero turns the slow-body guard off, and Kestrel refuses a grace period of a second or less.
        if (bytesPerSecond <= 0)
        {
            throw new InvalidOperationException($"Kestrel:Limits:{rate.Key}:BytesPerSecond must be a positive number.");
        }

        if (gracePeriod <= TimeSpan.FromSeconds(1))
        {
            throw new InvalidOperationException($"Kestrel:Limits:{rate.Key}:GracePeriod must be a time span longer than 1 second.");
        }

        return new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(bytesPerSecond, gracePeriod);
    }

    private static void AddOpenApiDocument(IServiceCollection services, IConfiguration configuration)
    {
        // Config wins, and the environment supplies the default, so Development keeps Swagger with
        // no configuration at all while production stays off unless it is asked for. Defaulting to
        // false everywhere would have removed it for every developer.
        var swaggerOnByDefault = barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services);
        if (configuration.GetValue("Swagger:Enabled", swaggerOnByDefault))
        {
            services.SwaggerDocument(o =>
            {
                // FastEndpoints tags by path segment, and every route here starts /api/, so all but
                // the three endpoints that tag themselves landed on one tag: "Api". A generator
                // groups methods by tag, so that document generates one class with every method on
                // it. Off, and NamespaceTagProcessor tags by namespace instead.
                o.AutoTagPathSegmentIndex = 0;
                o.DocumentSettings = s =>
                {
                    s.OperationProcessors.Add(new barakoCMS.Infrastructure.OpenApi.NamespaceTagProcessor());
                    s.DocumentProcessors.Add(new barakoCMS.Infrastructure.OpenApi.EcmaPatternProcessor());
                };
            });
        }

        // Holds the rendered OpenAPI document per tenant. Registered whether or not Swagger is on,
        // because the content-type endpoints invalidate it and a constructor dependency that exists
        // only under a config flag is a startup failure waiting for the first deployment that turns
        // the flag off. Nothing populates it when Swagger is off, so it costs an empty dictionary.
        services.AddSingleton<barakoCMS.Infrastructure.OpenApi.DeliveryDocumentCache>();
    }

    private static void AddHealthProbes(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = ResolveConnectionString(configuration, barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services));

        // Thresholds are configurable. The memory default is deliberately generous:
        // .NET's server GC holds ~1.3GB of private memory on an idle container, so a
        // 1GB ceiling reports Unhealthy on a perfectly healthy boot.
        var maxMemoryMb = configuration.GetValue<long?>("HealthChecks:MaxPrivateMemoryMegabytes") ?? 4096;
        var minFreeDiskMb = configuration.GetValue<long?>("HealthChecks:MinimumFreeDiskMegabytes") ?? 512;

        // Liveness answers "is this process wedged, restart it". Readiness answers "can this process
        // serve traffic right now". Only a check a restart can actually fix belongs on liveness, so
        // the tags split like this:
        //
        //   live  : Memory                         a process past its private-memory ceiling is
        //                                          exactly what a restart clears.
        //   ready : Database, Disk Space, Memory,  none of these is fixed by killing the process,
        //           Startup Seeding                and the database one is shared, so tagging it
        //                                          live would restart every replica at once on a
        //                                          single Postgres blip.
        //
        // See issue #281.
        services.AddSingleton<barakoCMS.Infrastructure.Health.StartupSeedGate>();

        // A stopped projection shard halts every workflow and is invisible to the checks above:
        // the database is up, the disk is fine, memory is fine, and nothing fires. Degraded rather
        // than Unhealthy on purpose; see ProjectionLag.
        var maxProjectionLag = configuration.GetValue<long?>("HealthChecks:MaxProjectionLagEvents")
            ?? barakoCMS.Infrastructure.Health.ProjectionLag.DefaultTolerance;

        services.AddHealthChecks()
            .AddNpgSql(connectionString, name: "Database", tags: new[] { "db", "ready" })
            .AddDiskStorageHealthCheck(setup =>
            {
                setup.AddDrive(@"/", minimumFreeMegabytes: minFreeDiskMb);
                setup.CheckAllDrives = false;
            }, name: "Disk Space", tags: new[] { "disk", "ready" })
            .AddPrivateMemoryHealthCheck(
                maxMemoryMb * 1024 * 1024,
                name: "Memory",
                tags: new[] { "memory", "live", "ready" })
            .AddCheck<barakoCMS.Infrastructure.Health.StartupSeedHealthCheck>(
                "Startup Seeding",
                tags: new[] { "seed", "ready" })
            // Neither live nor ready on purpose. A halted shard is not fixed by killing this
            // process, and it reports Degraded rather than Unhealthy, so putting it on readiness
            // would risk pulling every replica out of service over workflow lag. It is here to be
            // seen on the health page, not to gate traffic. See ProjectionLag.
            .AddCheck<barakoCMS.Infrastructure.Health.WorkflowProjectionHealthCheck>(
                barakoCMS.Infrastructure.Health.WorkflowProjectionHealthCheck.Name,
                tags: new[] { "workflow", "projection" });

        services.AddSingleton(sp => new barakoCMS.Infrastructure.Health.WorkflowProjectionHealthCheck(
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<barakoCMS.Infrastructure.Observability.HostMetrics>().Factory,
            maxProjectionLag));
    }

    internal static void AddHostOwnedTokenKey(IServiceCollection services)
    {
        var developmentHost = barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services);

        // FastEndpoints keeps the validation key in a process-wide static (JwtSigningOptions) that
        // the bearer options read through a resolver, so a second host in the process decided which
        // key the first one validated with. Set the key on this host's own options instead, read
        // from this host's configuration when the options are first built.
        services.AddOptions<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
                Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme)
            .PostConfigure<IConfiguration, barakoCMS.Infrastructure.Auth.JwtKeyFallback>((o, config, fallback) =>
            {
                var key = barakoCMS.Infrastructure.Auth.JwtKeySource.Resolve(config, developmentHost, fallback);

                o.TokenValidationParameters.IssuerSigningKeyResolver = null;
                o.TokenValidationParameters.IssuerSigningKey =
                    new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(barakoCMS.Infrastructure.Auth.JwtKeySource.Bytes(key));
            });

        // The one place this host's tokens are signed. See IJwtMinter.
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<barakoCMS.Infrastructure.Security.JwtKeyWarningCheck>();
        services.AddSingleton<barakoCMS.Infrastructure.Auth.IJwtMinter>(sp => new barakoCMS.Infrastructure.Auth.JwtMinter(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>(),
            sp.GetRequiredService<barakoCMS.Infrastructure.Auth.JwtKeyFallback>()));
    }

    // The one read of the JWT__Key environment variable, kept on this host for a blank JWT:Key
    // so no later mint or validation reaches into the process environment, which another host
    // in the process may have changed. See JwtKeySource.
    private static barakoCMS.Infrastructure.Auth.JwtKeyFallback RegisterJwtKeyFallback(
        IServiceCollection services, Func<string, string?> readEnvironment)
    {
        var fallback = new barakoCMS.Infrastructure.Auth.JwtKeyFallback(readEnvironment("JWT__Key"));
        services.TryAddSingleton(fallback);
        return fallback;
    }

    internal static void AddJwtAndApiKeyAuth(IServiceCollection services, IConfiguration configuration) =>
        AddJwtAndApiKeyAuth(services, configuration, Environment.GetEnvironmentVariable);

    /// <param name="readEnvironment">How the one environment read is made, so a test can say what the process held.</param>
    internal static void AddJwtAndApiKeyAuth(
        IServiceCollection services, IConfiguration configuration, Func<string, string?> readEnvironment)
    {
        var fallback = RegisterJwtKeyFallback(services, readEnvironment);

        // Validate JWT key exists and has minimum length for security. Fail fast rather than
        // booting with broken or insecure auth. Fail fast on a missing, too-short, or placeholder
        // key. See JwtKeyGuard for why a length check alone is not enough (the shipped k8s manifest
        // carries a length-valid placeholder).
        var jwtKey = barakoCMS.Infrastructure.Security.JwtKeyGuard.Validate(
            barakoCMS.Infrastructure.Auth.JwtKeySource.Read(configuration, fallback),
            barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services));

        services.AddAuthenticationJwtBearer(
            s => s.SigningKey = jwtKey,
            o =>
            {
                var p = o.TokenValidationParameters;
                p.ValidateIssuerSigningKey = true;
                p.ValidateIssuer = true;
                p.ValidateAudience = true;
                p.ValidIssuer = configuration["JWT:Issuer"];
                p.ValidAudience = configuration["JWT:Audience"];

                p.NameClaimType = "Username";
                p.RoleClaimType = System.Security.Claims.ClaimTypes.Role;

                // Strict token expiration - no clock skew tolerance
                p.ClockSkew = TimeSpan.Zero;

                // SignalR sends the token as access_token in the query string when the transport
                // cannot carry a header (WebSockets from a browser). Read there for hub paths only,
                // so a token pasted into any other URL is not accepted.
                o.Events ??= new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents();
                var prior = o.Events.OnMessageReceived;
                o.Events.OnMessageReceived = async ctx =>
                {
                    await prior(ctx);
                    if (string.IsNullOrEmpty(ctx.Token)
                        && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs")
                        && ctx.Request.Query["access_token"].ToString() is { Length: > 0 } fromQuery)
                    {
                        ctx.Token = fromQuery;
                    }
                };
            });

        // Second auth scheme for machine callers: `Authorization: Bearer bcms_...` API keys. A policy
        // scheme sniffs the bearer token and forwards bcms_ tokens to the API-key handler, everything
        // else to the JWT handler — so both credential types work on the same endpoints and all
        // existing Roles()/permission checks apply to whichever principal comes out.
        const string smartScheme = "JwtOrApiKey";
        services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = smartScheme;
                options.DefaultChallengeScheme = smartScheme;
            })
            .AddScheme<barakoCMS.Infrastructure.Auth.ApiKeyAuthenticationOptions, barakoCMS.Infrastructure.Auth.ApiKeyAuthenticationHandler>(
                barakoCMS.Infrastructure.Auth.ApiKeyAuthenticationHandler.SchemeName, _ => { })
            .AddScheme<barakoCMS.Infrastructure.Auth.Stations.StationAuthenticationOptions, barakoCMS.Infrastructure.Auth.Stations.StationAuthenticationHandler>(
                barakoCMS.Infrastructure.Auth.Stations.StationAuthenticationHandler.SchemeName, _ => { })
            .AddPolicyScheme(smartScheme, smartScheme, options =>
            {
                options.ForwardDefaultSelector = ctx =>
                {
                    // A station key in the header, or in the query string on a hub path only.
                    if (barakoCMS.Infrastructure.Auth.Stations.StationKeys.Presented(ctx.Request) is not null)
                        return barakoCMS.Infrastructure.Auth.Stations.StationAuthenticationHandler.SchemeName;

                    var header = ctx.Request.Headers.Authorization.ToString();
                    return header.StartsWith("Bearer " + barakoCMS.Infrastructure.Auth.ApiKeyService.Prefix, StringComparison.Ordinal)
                        ? barakoCMS.Infrastructure.Auth.ApiKeyAuthenticationHandler.SchemeName
                        : Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
                };
            });
        barakoCMS.Infrastructure.Auth.ApiKeyServiceRegistration.AddApiKeyServices(services);

        services.AddAuthorization();
    }

    // Named once so the two branches below cannot drift apart, which is the other way this
    // fails silently: a deployment with CORS:AllowedOrigins set behaves differently from one
    // without, and only one of them is what anybody runs in production.
    private static readonly string[] BrowserReadableHeaders =
    [
        "ETag",
        barakoCMS.Features.Monitoring.Meta.ApiContract.HeaderName,
        barakoCMS.Features.Monitoring.Meta.ApiContract.DeliveryHeaderName,
        Microsoft.Net.Http.Headers.HeaderNames.RetryAfter,
        barakoCMS.Infrastructure.Caching.DeliveryCache.ClassHeader,
        barakoCMS.Infrastructure.Caching.DeliveryCache.SurrogateKeyHeader,
        barakoCMS.Infrastructure.Caching.DeliveryCache.CacheTagHeader,
        barakoCMS.Infrastructure.Caching.DeliveryCache.TagsDroppedHeader,
        barakoCMS.Infrastructure.Auth.Mfa.StepUp.RequiredHeader,
    ];

    private static void AddHstsAndCors(IServiceCollection services, IConfiguration configuration)
    {
        var developmentHost = barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services);

        // Strict-Transport-Security. Registered here, applied by UseHsts outside Development.
        services.AddHsts(options =>
            barakoCMS.Infrastructure.Security.HstsPolicy.Configure(options, configuration));

        services.AddCors(options =>
        {
            // Response headers a browser is allowed to read cross-origin.
            //
            // AllowAnyHeader() below governs which *request* headers a preflight permits, which is a
            // different list, and conflating the two is how this went wrong. Without an explicit
            // Access-Control-Expose-Headers, JavaScript sees only the seven CORS-safelisted response
            // headers, and everything else is simply absent: no error, no warning, no CORS message.
            // curl shows them because curl does not enforce CORS. See #680.
            //
            //   ETag                     #565 gave Content optimistic concurrency. GET returns it and
            //                            PUT takes it back as If-Match, so a client that cannot read
            //                            it cannot participate, and two editors overwrite each other.
            //   X-Api-Contract-Version   ApiContract documents this as the header a caller reads to
            //                            decide whether it can drive this API at all.
            //   X-Delivery-Contract-Version   The same for a site that reads delivery from a browser.
            //
            //   Retry-After              A 429 from the rate limiter and a 409 from a busy collection
            //                            sync say when to come back. The console shows that wait.
            //
            //   X-Barako-Cache-Class, Surrogate-Key, Cache-Tag, X-Barako-Cache-Tags-Dropped
            //                            How long a delivery read may be kept and what it was built
            //                            from (#973), for a renderer that reads delivery in a browser.
            //                            Last-Modified needs no entry: it is safelisted.
            //
            //   X-Step-Up-Required       Set on the 403 that asks for a step-up proof. A browser client
            //                            reads it to know it should ask for a code and retry.
            options.AddPolicy(barakoCMS.Infrastructure.Security.TenantDomainCorsPolicyProvider.PolicyName, builder =>
            {
                // CORS__AllowedOrigins as an environment variable, CORS:AllowedOrigins in
                // appsettings.json; configuration binding treats them as the same key.
                var allowedOrigins = ResolveCorsOrigins(
                    configuration["CORS:AllowedOrigins"],
                    developmentHost);

                if (allowedOrigins.Length > 0)
                {
                    builder.WithOrigins(allowedOrigins)
                           .AllowAnyMethod()
                           .AllowAnyHeader()
                           .WithExposedHeaders(BrowserReadableHeaders)
                           .AllowCredentials();
                }
                else
                {
                    builder.WithOrigins().WithExposedHeaders(BrowserReadableHeaders);
                }
            });
        });

        // Adds a tenant's registered domains to the policy above when CORS:AllowTenantDomains is on.
        barakoCMS.Infrastructure.Security.TenantDomainCorsPolicyProvider.Register(services);
    }

    private static void AddPermissionResolution(IServiceCollection services)
    {
        services.AddScoped<IUserRepository, MartenUserRepository>();

        services.AddScoped<IConditionEvaluator, ConditionEvaluator>();
        
        // One set of expiry sources per host, beside the singleton cache they expire. Not static, or a
        // second host in the process would expire this one's decisions.
        services.AddSingleton<PermissionExpiry>();
        services.AddScoped<PermissionResolver>(); // Inner resolver
        services.AddScoped<IPermissionResolver, CachedPermissionResolver>(); // Cached decorator
    }

    private static void AddSecurityServices(IServiceCollection services)
    {
        // Security Services
        // The only place an access token is minted — it owns the "may this user hold a token for
        // this tenant?" check, so no endpoint can skip it by omission. See ITokenIssuer.
        services.AddScoped<barakoCMS.Infrastructure.Auth.ITokenIssuer, barakoCMS.Infrastructure.Auth.TokenIssuer>();
        AddHostOwnedTokenKey(services);
        services.AddSingleton<barakoCMS.Infrastructure.Auth.LockoutNoticeSender>();
        services.AddHostedService(sp => sp.GetRequiredService<barakoCMS.Infrastructure.Auth.LockoutNoticeSender>());
        services.AddSingleton<barakoCMS.Infrastructure.Auth.AuthMailQueue>();
        services.AddHostedService(sp => sp.GetRequiredService<barakoCMS.Infrastructure.Auth.AuthMailQueue>());
        services.AddSingleton<barakoCMS.Infrastructure.Auth.AccountLockout>();
        services.AddSingleton<barakoCMS.Infrastructure.Auth.Passkeys.PasskeyRelyingParty>();
        services.AddScoped<barakoCMS.Infrastructure.Auth.Passkeys.PasskeyProof>();
        services.AddScoped<barakoCMS.Infrastructure.Auth.Mfa.MfaSignIn>();
        services.AddScoped<barakoCMS.Infrastructure.Auth.Mfa.MfaFactors>();
        services.AddHostedService<barakoCMS.Infrastructure.Auth.Passkeys.PasskeySettingsCheck>();
        services.AddHostedService<barakoCMS.Infrastructure.Auth.RefreshRetryWindowCheck>();
        services.AddScoped<ITokenRevocationService, TokenRevocationService>();
        services.AddScoped<ISessionEpochService, SessionEpochService>();
        services.AddScoped<IPasswordPolicyValidator, PasswordPolicyValidator>();
    }

    private static void AddCaches(IServiceCollection services)
    {
        // Memory Cache for token revocation and permissions
        services.AddMemoryCache(options =>
        {
            options.SizeLimit = 10000; // Max 10000 cached items
            options.CompactionPercentage = 0.25; // Remove 25% when limit hit
        });

        // Output Cache, so an endpoint's Options(x => x.CacheOutput(...)) is more than metadata.
        // See #545: this was missing, so every endpoint's CacheOutput policy was silently ignored.
        services.AddOutputCache();
        barakoCMS.Infrastructure.Caching.DeliveryOutputCacheStore.Register(services);

        // The delivery response cache (#562) is off unless Delivery:ResponseCache:Enabled is set, and
        // its size bounds only apply then, so the output cache keeps its defaults for everyone else.
        services.AddOptions<barakoCMS.Infrastructure.Caching.DeliveryResponseCacheOptions>()
            .BindConfiguration(barakoCMS.Infrastructure.Caching.DeliveryResponseCacheOptions.SectionName);

        // Cache tag bounds (#561): read once, clamped, with a warning at start for what was changed.
        services.AddSingleton(sp => barakoCMS.Infrastructure.Caching.DeliveryTagBounds.Read(
            sp.GetRequiredService<IConfiguration>(), out _));
        services.AddHostedService<barakoCMS.Infrastructure.Caching.DeliveryTagBoundsCheck>();

        services.AddOptions<Microsoft.AspNetCore.OutputCaching.OutputCacheOptions>()
            .Configure<Microsoft.Extensions.Options.IOptions<barakoCMS.Infrastructure.Caching.DeliveryResponseCacheOptions>>(
                (output, cache) =>
                {
                    if (!cache.Value.Enabled)
                        return;

                    output.SizeLimit = Math.Max(1, cache.Value.SizeLimitMegabytes) * 1024L * 1024L;
                    output.MaximumBodySize = Math.Max(1, cache.Value.MaxBodyKilobytes) * 1024L;
                });
    }

    private static void MapContentDocuments(StoreOptions options)
    {
        options.Schema.For<Content>()
            .DocumentAlias("contents")
            // #565 / D16: the document a client reads and writes through GET/PUT gets the same
            // protection WorkflowRun, JobRecord and the rest already have below. Event-sourced
            // types keep their own expected-version check on the stream (D3); this is the
            // document itself, which every content type is stored as regardless of sourcing mode.
            // The Update endpoint reads the version via MetadataForAsync and binds it back with
            // UpdateExpectedVersion, so GET's ETag and PUT's If-Match round-trip through it.
            .UseOptimisticConcurrency(true)
            .Index(x => x.ContentType)  // Frequently filtered
            // The uniqueness checks compare the type ignoring case, which the index above cannot
            // serve. An existing database needs migrations/5.5.0/content-type-lower-index.sql.
            .Index(x => x.ContentType, idx =>
            {
                idx.Casing = Marten.Schema.ComputedIndex.Casings.Lower;
                idx.Name = "mt_doc_contents_idx_content_type_lower";
            })
            .Index(x => x.CreatedAt)    // Frequently sorted
            .Index(x => x.UpdatedAt)
            .Index(x => x.Status)
            .Index(x => new { x.ContentType, x.CreatedAt })
            .Index(x => new { x.ContentType, x.Status }); // Composite for status filtering
            // NOTE: no dedicated index on ScheduledPublishAt/ScheduledUnpublishAt. The scheduler
            // sweep leads with Status (indexed above), which is the selective predicate; the
            // schedule-time comparison is a cheap secondary filter. Adding indexes here would be a
            // delta on the existing mt_doc_contents table, which the prod/playground AutoCreate.
            // CreateOnly policy refuses at startup (there is no online-migration step yet — H.40).

        // The name is the lookup key for a content type: ContentValidatorService, SensitivityService
        // and the search-text backfill all resolve a definition by it, and each resolved a
        // duplicate differently. Uniqueness was enforced only by a read before the write, so two
        // concurrent creates both missed the read and both inserted. PerTenant, not global: under
        // conjoined tenancy one customer's "article" must not block another's.
        //
        // On an existing database this index is NOT created: production runs AutoCreate.CreateOnly,
        // which never alters an object that already exists. Such a store keeps today's
        // read-then-write behaviour until the index is applied by hand. See
        // migrations/4.0.0/3.x-to-4.0.sql, which also finds the duplicates that would make the
        // CREATE UNIQUE INDEX fail.
        // The sourcing decision, keyed by the content type NAME rather than by the definition's
        // id, so deleting a type and creating it again finds the standing answer instead of
        // arriving at the opposite one. Tenant-scoped like the definitions it describes: one
        // customer's "article" being event sourced says nothing about another's.
        options.Schema.For<ContentTypeSourcingPolicy>()
            .DocumentAlias("content_type_sourcing_policies")
            .Identity(x => x.Name);

        options.Schema.For<ContentTypeDefinition>()
            .Index(x => x.Name, idx =>
            {
                // Lookups compare ignoring case, so the index has to as well (#1158). An existing
                // database needs migrations/5.1.0/1158-content-type-name-index-ignore-case.sql.
                idx.Casing = Marten.Schema.ComputedIndex.Casings.Lower;
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        // A field change's progress is a load, a batch and a save. Two runs of one change, a resumed
        // job beside the one it was meant to replace, must not both commit a batch from one cursor:
        // a convert would map an already mapped value again.
        options.Schema.For<FieldChange>()
            .UseOptimisticConcurrency(true);

        // Navigation menus are a "menu" content type served through public delivery, not a bespoke
        // doc. Keeping them as content keeps them pluggable and drops a whole CRUD surface. The old
        // Menu document + /api/menus endpoints were removed; existing "menus" tables are just left
        // orphaned (safe under AutoCreate.CreateOnly, which never alters or drops them).
    }

    private static void MapIdentityAndSettingsDocuments(StoreOptions options)
    {
        options.Storage.Add(new barakoCMS.Infrastructure.Schema.SlugKeySchema(options));

        // Unique on the normalised values, because that is what every lookup compares. Indexed on
        // the stored Username and Email, two accounts could hold "A@example.com" and
        // "a@example.com": two values to the index, one to the query that checked first. An
        // existing database needs migrations/4.2.0/user-normalized-identity.sql (#638).
        options.Schema.For<User>()
            .SingleTenanted() // global identity — a user exists once across all tenants
            .DocumentAlias("users")
            .Index(x => x.NormalizedUsername, idx => idx.IsUnique = true)
            .Index(x => x.NormalizedEmail, idx => idx.IsUnique = true);
        
        // Global (single-tenanted) platform + auth infrastructure. Identity, roles, tokens, OTP,
        // idempotency and settings live once across all tenants — otherwise per-club role
        // resolution (Membership references global role ids) and token revocation would silently
        // fail inside a club's partition. Only domain content below stays tenant-scoped.
        options.Schema.For<SystemSetting>()
            .SingleTenanted()
            .DocumentAlias("system_settings");

        MapPendingBuilds(options);
        MapPendingCdnPurges(options);
        MapOnDemandDocuments(options);
        options.Schema.For<barakoCMS.Modules.ModuleSeededType>().MultiTenanted().DocumentAlias("module_seeded_types");
        // migrations/6.0.0/rollup-marks.sql creates the table in an existing database.
        options.Schema.For<barakoCMS.Infrastructure.Rollups.RollupMark>().MultiTenanted().DocumentAlias("rollup_marks");
        MapRollupStorage(options);
        // Global: a webhook carries no tenant, and the receiver has to find a replay before it
        // knows whose data the event touches.
        options.Schema.For<InboundWebhookEvent>()
            .SingleTenanted()
            .DocumentAlias("inbound_webhook_events");
        MapScratchRuns(options);
    }

    // migrations/6.0.0/scratch-runs.sql creates the table in an existing database. Global: the ledger of scratch
    // tenants belongs to no tenant, and the janitor reads every row of it.
    private static void MapScratchRuns(StoreOptions options) =>
        options.Schema.For<barakoCMS.Infrastructure.Multitenancy.ScratchRun>()
            .SingleTenanted()
            .DocumentAlias("scratch_runs");

    /// <summary>What the rollup sweep and its windows need stored. An existing database needs the 6.0.0 scripts named here.</summary>
    private static void MapRollupStorage(StoreOptions options)
    {
        // migrations/6.0.0/rollup-sweep-state.sql creates the table in an existing database.
        options.Schema.For<barakoCMS.Infrastructure.Rollups.RollupSweepState>().MultiTenanted().DocumentAlias("rollup_sweep_state");

        // A rollup window on createdAt reads one tenant's entries of one type in a time range, with
        // the type compared ignoring case as the aggregate does.
        // migrations/6.0.0/content-type-created-at-tenant-index.sql creates the index in an existing database.
        options.Schema.For<Content>().Index(x => new { x.ContentType, x.CreatedAt }, idx =>
        {
            idx.Casing = Marten.Schema.ComputedIndex.Casings.Lower;
            idx.Name = "mt_doc_contents_idx_content_type_created_at_tenant";
            idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
        });
    }

    // The changed-since poll orders workflow runs by (UpdatedAt, id), so the index carries both.
    // The name is what migrations/5.1.0/workflow-run-updated-at-index.sql creates.
    private static readonly System.Linq.Expressions.Expression<Func<WorkflowRun, object>>[] WorkflowRunUpdatedAtThenId =
        [x => x.UpdatedAt, x => x.Id];

    private const string WorkflowRunUpdatedAtThenIdIndex = "mt_doc_workflow_runs_idx_updated_at_id";

    // The run list counts runs per status for a tenant, optionally for one workflow or one entry. Each
    // index carries the status and the tenant, so each capped count stays inside one index range. An
    // existing database needs migrations/5.7.2/workflow-run-*tenant-index.sql.
    private static MartenRegistry.DocumentMappingExpression<WorkflowRun> WithRunCountIndexes(
        this MartenRegistry.DocumentMappingExpression<WorkflowRun> runs) => runs
        .Index(x => x.Status, PerTenantIndex("mt_doc_workflow_runs_idx_status_tenant"))
        .Index(x => new { x.WorkflowDefinitionId, x.Status }, PerTenantIndex("mt_doc_workflow_runs_idx_workflow_status_tenant"))
        .Index(x => new { x.ContentId, x.Status }, PerTenantIndex("mt_doc_workflow_runs_idx_content_status_tenant"));

    private static Action<Marten.Schema.ComputedIndex> PerTenantIndex(string name) => idx =>
    {
        idx.Name = name;
        idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
    };

    private static void MapActionLinkUses(StoreOptions options) =>
        options.Schema.For<ActionLinkUse>()
            .MultiTenanted()
            .DocumentAlias("action_link_uses")
            .Index(x => x.ExpiresAt)
            // A run waiting for a link to be answered asks whether one was confirmed for its entry, on every
            // transition of that entry. migrations/6.0.0/action-link-use-content-id-index.sql creates the index
            // in an existing database. Partial, so the marks stored before the column was kept carry no entry.
            .Index(x => x.ContentId, idx =>
            {
                idx.Name = "mt_doc_action_link_uses_idx_content_id";
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
                idx.Predicate = "(data ->> 'ContentId') is not null";
            });

    private static void MapTenantScopedDocuments(StoreOptions options, IConfiguration configuration)
    {
        options.Schema.For<LocaleSettings>()
            .MultiTenanted()
            .DocumentAlias("locale_settings");
        MapTenantPackages(options);

        // Conjoined multi-tenant, deliberately, unlike the settings documents above. A credential
        // belongs to the tenant that added it, and one tenant's admin reaching another's is the
        // exact failure #287 found in the daemon.
        // Conjoined, and the unique index is PerTenant for the same reason the connector slug is:
        // one tenant taking "/about" must not stop every other tenant having one.
        options.Schema.For<UrlRedirect>()
            .MultiTenanted()
            .DocumentAlias("url_redirects")
            .Index(x => x.FromPath, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        // Conjoined: a share link opens one tenant's site and must never redeem on another's.
        options.Schema.For<SiteShareLink>()
            .MultiTenanted()
            .DocumentAlias("site_share_links")
            .Index(x => x.ExpiresAt)
            .Index(x => x.KeyHash, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        // Conjoined: a link is spent in the tenant that issued it.
        MapActionLinkUses(options);
        options.Schema.For<barakoCMS.Infrastructure.Links.SignedLinkUse>()
            .DocumentAlias("signed_link_uses");

        options.Schema.For<Connector>()
            .MultiTenanted()
            .DocumentAlias("connectors")
            .Index(x => x.Slug, idx =>
            {
                idx.IsUnique = true;
                // PerTenant, or the index is global and the first tenant to take "company-jira"
                // stops every other tenant using that name. Marten does not infer this from the
                // document being multi-tenanted, which is why ContentTypeDefinition says it too.
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        options.Schema.For<RequestDefinition>()
            .MultiTenanted()
            .DocumentAlias("request_definitions")
            .Index(x => x.Slug, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        options.Schema.For<QueryDefinition>()
            .MultiTenanted()
            .DocumentAlias("query_definitions")
            .Index(x => x.Slug, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        MapScreens(options);

        options.Schema.For<CollectionSync>()
            .MultiTenanted()
            .DocumentAlias("collection_syncs")
            .Index(x => x.Slug, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });

        MapWorkflowRunDocument(options);

        options.Schema.For<barakoCMS.Features.Workflows.ScheduleClaim>()
            .MultiTenanted()
            .DocumentAlias("workflow_schedule_claims")
            .Index(x => x.WorkflowId);

        barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitioning.MapDocument(
            options, barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitioning.IsEnabled(configuration));

        options.Schema.For<OutboxMessage>()
            .MultiTenanted()
            .DocumentAlias("outbox_messages")
            // Two nodes polling the same table both load a due message and only one lease wins.
            .UseOptimisticConcurrency(true)
            .Index(x => x.Status).Index(x => x.NextAttemptAt);

        options.Schema.For<WorkflowFieldApplyMarker>()
            .MultiTenanted()
            .DocumentAlias("workflow_field_apply_markers")
            // Same reason WorkflowRun above has it: loading it, deciding, and saving it is a
            // read, a check and a write with nothing between them, and two nodes racing the
            // same key must not both silently win.
            .UseOptimisticConcurrency(true)
            .Index(x => x.AppliedAt);

        options.Schema.For<ConnectorSecret>()
            .MultiTenanted()
            .DocumentAlias("connector_secrets")
            .Index(x => x.ConnectorId);

        // Conjoined: a job belongs to the tenant of the request that queued it, and the list
        // shows one tenant's. The tenant column is mapped onto the document so a worker, which
        // has no request, can open a session for the right partition when it updates a record.
        // Optimistic concurrency is the claim: two nodes polling the same table both load a
        // pending job and only one save wins.
        options.Schema.For<JobRecord>()
            .MultiTenanted()
            .DocumentAlias("jobs")
            .UseOptimisticConcurrency(true)
            .Metadata(m => m.TenantId.MapTo(x => x.TenantId))
            .Index(x => x.QueueID)
            .Index(x => x.State)
            .Index(x => x.ExecuteAfter);
    }

    // migrations/6.0.0/tenant-packages.sql and tenant-package-files.sql create the tables in an existing database.
    private static void MapTenantPackages(StoreOptions options)
    {
        options.Schema.For<barakoCMS.Features.Config.Packages.TenantPackage>()
            .MultiTenanted()
            .DocumentAlias("tenant_packages")
            .UseOptimisticConcurrency(true);
        options.Schema.For<barakoCMS.Features.Config.Packages.TenantPackageFile>()
            .MultiTenanted()
            .DocumentAlias("tenant_package_files");
        MapTenantExportJobs(options);
        MapTenantImportJobs(options);
        MapConfigTestCases(options);
    }

    // migrations/6.0.0/config-test-cases.sql creates the table in an existing database. The key is unique per
    // tenant, so one tenant naming a case "invoice-approved" does not stop another using the key.
    private static void MapConfigTestCases(StoreOptions options)
    {
        options.Schema.For<barakoCMS.Features.Config.TestCases.ConfigTestCase>()
            .MultiTenanted()
            .DocumentAlias("config_test_cases")
            .Index(x => x.Key, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });
    }

    // migrations/6.0.0/tenant-export-jobs.sql creates the table in an existing database. Conjoined, so a job lives in
    // the partition of the tenant it exports and the tenant erase removes it with the rest.
    private static void MapTenantExportJobs(StoreOptions options)
    {
        // Optimistic, because Marten checks a write against the version its session remembers only on a mapping that is. A
        // session remembers the version of a job it loaded, so a run that stores a job after loading it in the same session
        // is refused when an operator's cancel landed in between, and the cancel is not written over.
        options.Schema.For<barakoCMS.Features.Tenants.Exports.TenantExportJob>()
            .MultiTenanted()
            .UseOptimisticConcurrency(true)
            .DocumentAlias("tenant_export_jobs");
    }

    // migrations/6.0.0/tenant-import-jobs.sql creates the table in an existing database. Conjoined, so a job lives in
    // the partition of the handle it imports into and the tenant erase removes it with the rest. Internal so the
    // migration test can declare the same mapping in a database of its own.
    internal static void MapTenantImportJobs(StoreOptions options)
    {
        // Optimistic for the reason the export job is: a session that loaded the job and stores it again is refused when
        // a cancel landed in between, and the cancel is not written over.
        options.Schema.For<barakoCMS.Features.Tenants.Imports.TenantImportJob>()
            .MultiTenanted()
            .UseOptimisticConcurrency(true)
            .DocumentAlias("tenant_import_jobs");
    }

    // migrations/6.0.0/screens.sql creates the table in an existing database. The slug is unique per tenant,
    // so one tenant taking "till" does not stop another using it.
    private static void MapScreens(StoreOptions options)
    {
        options.Schema.For<barakoCMS.Features.Screens.ScreenDefinition>()
            .MultiTenanted()
            .DocumentAlias("screens")
            .Index(x => x.Slug, idx =>
            {
                idx.IsUnique = true;
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
            });
    }

    private static void MapWorkflowRunDocument(StoreOptions options)
    {
        options.Schema.For<WorkflowRun>()
            .MultiTenanted()
            .DocumentAlias("workflow_runs")
            // The claim is a read, a check and a write with nothing between them, and two nodes
            // must not both take the same attempt. This is what refuses the second one.
            .UseOptimisticConcurrency(true)
            .Index(x => x.Status).Index(x => x.CreatedAt).Index(WorkflowRunUpdatedAtThenId, idx => idx.Name = WorkflowRunUpdatedAtThenIdIndex).Index(x => new { x.WorkflowDefinitionId, x.UpdatedAt, x.Id }, idx => idx.Name = "mt_doc_workflow_runs_idx_workflow_updated_at")
            // Waking the runs parked on one entry reads by this key. migrations/6.0.0/workflow-run-parked-key-index.sql
            // creates the index in an existing database.
            // Partial: only the runs that are parked have a key, and a table of finished runs
            // would otherwise carry an entry for each.
            .Index(x => x.ParkedKey, idx =>
            {
                idx.Name = "mt_doc_workflow_runs_idx_parked_key";
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
                idx.Predicate = "(data ->> 'ParkedKey') is not null";
            })
            // A repeat of a callback that already resumed a run is found by this key.
            // migrations/6.0.0/workflow-run-used-callback-key-index.sql creates the index in an existing
            // database. Partial, so only the runs that had a callback step carry an entry.
            .Index(x => x.UsedCallbackKey, idx =>
            {
                idx.Name = "mt_doc_workflow_runs_idx_used_callback_key";
                idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
                idx.Predicate = "(data ->> 'UsedCallbackKey') is not null";
            })
            .WithRunCountIndexes();
        options.Listeners.Add(new barakoCMS.Infrastructure.Workflows.WorkflowRunStampListener());
    }

    private static void MapIdempotencyRecords(StoreOptions options)
    {
        options.Schema.For<IdempotencyRecord>()
            .SingleTenanted()
            .DocumentAlias("idempotency_records")
            .Index(x => x.Key, idx => idx.IsUnique = true)  // Unique constraint prevents race condition
            // The retention sweep and its count filter and order on CreatedAt. An existing database
            // needs migrations/5.5.0/idempotency-created-at-index.sql.
            .Index(x => x.CreatedAt);
    }

    private static void MapTenantSettingsDocuments(StoreOptions options)
    {
        // One row per tenant, found by an id derived from the slug (like the per-tenant mail row), so
        // the resolver can read any tenant outside a request.
        options.Schema.For<TenantSettings>()
            .SingleTenanted()
            .DocumentAlias("tenant_settings");

        // One row per tenant for CDN purge, found by an id derived from the slug. A new table;
        // migrations/5.9.0/561-cdn-purge-settings.sql adds it to an existing database.
        options.Schema.For<barakoCMS.Infrastructure.Caching.Purge.CdnPurgeSettings>()
            .SingleTenanted()
            .DocumentAlias("cdn_purge_settings");
    }

    private static void MapGlobalDocuments(StoreOptions options)
    {
        options.Schema.For<EmailSettings>()
            .SingleTenanted() // one mail provider for the deployment, not one per tenant
            .DocumentAlias("email_settings");

        MapTenantSettingsDocuments(options);

        // Stored in one table for the deployment, with the owning tenant kept as data. A name is
        // unique within a tenant, and among platform roles: NULLS NOT DISTINCT makes the platform
        // roles, which have no tenant, one group. migrations/5.0.0/role-tenancy.sql replaces the
        // unique index on name alone with this one, under this name.
        options.Schema.For<Models.Role>()
            .SingleTenanted()
            .DocumentAlias("roles")
            .Index(x => new { x.TenantSlug, x.Name }, idx =>
            {
                idx.IsUnique = true;
                idx.NullsNotDistinct = true;
                idx.Name = "mt_doc_roles_uidx_tenant_slug_name";
            });

        options.Schema.For<RefreshToken>()
            .SingleTenanted() // token lifecycle is global, independent of which club is in the URL
            .DocumentAlias("refresh_tokens")
            // Optimistic concurrency so a single refresh token cannot be rotated twice
            // concurrently (defeats refresh-token reuse/replay).
            .UseOptimisticConcurrency(true)
            .Index(x => x.TokenHash, idx => idx.IsUnique = true)  // what a presented token is looked up by
            .Index(x => x.Token, idx => idx.IsUnique = true)  // rows from before hashing; new rows leave it null
            .Index(x => x.UserId)  // Index for user queries
            .Index(x => x.ExpiresAt);  // Index for cleanup queries

        options.Schema.For<RevokedToken>()
            .SingleTenanted() // a revoked token must be revoked everywhere
            .DocumentAlias("revoked_tokens")
            .Index(x => x.TokenJti, idx => idx.IsUnique = true)  // Index for fast revocation check
            .Index(x => x.ExpiresAt);  // Index for cleanup queries

        MapIdempotencyRecords(options);

        options.Schema.For<OtpCode>()
            .SingleTenanted() // sign-in codes are keyed by global email, not by club
            .DocumentAlias("otp_codes")
            // Same reason RefreshToken and MfaSecret above have it, and this one was the odd
            // one out. Consuming a code is a read, a check and a write with nothing between
            // them, so two requests carrying the same code could both see Consumed still false
            // and both mint tokens. Device approval and passwordless sign-in both rest on this
            // path, and the login endpoint next door already uses an atomic Patch().Increment
            // for exactly this class of race.
            .UseOptimisticConcurrency(true)
            .Index(x => x.Email)
            .Index(x => x.ExpiresAt);

        options.Schema.For<MagicLinkToken>()
            .SingleTenanted() // keyed by global email; the tenant it signs in to is kept as data
            .DocumentAlias("magic_link_tokens")
            // Same reason OtpCode above has it. Two requests carrying one link must not both
            // sign in.
            .UseOptimisticConcurrency(true)
            .Index(x => x.Email)
            .Index(x => x.ExpiresAt);

        options.Schema.For<PendingRegistration>()
            .SingleTenanted() // a registration is for a global identity, like the user it becomes
            .DocumentAlias("pending_registrations")
            // Same reason OtpCode above has it. Consuming a token is a read, a check and a
            // write with nothing between them, and two requests carrying one token must not both
            // create an account.
            .UseOptimisticConcurrency(true)
            // No unique index on Username or Email, deliberately. Reserving either before
            // anybody proved the address would let an unauthenticated caller hold names and
            // block addresses without owning a mailbox. Uniqueness is enforced where it counts,
            // on the users table, and re-checked at verification.
            .Index(x => x.Email)
            .Index(x => x.ExpiresAt);

        options.Schema.For<MfaSecret>()
            .SingleTenanted() // second factor is per global identity, like the user and OTP codes
            .DocumentAlias("mfa_secrets")
            // Serialize concurrent verifies so the replay guard can't be beaten by a race: two
            // requests with the same code can't both read the old LastUsedTimeStep and both win.
            .UseOptimisticConcurrency(true);

        MapApiKeysAndAccounts(options);

        options.Schema.For<Station>()
            .SingleTenanted() // credentials are global, like API keys; the tenant is kept as data
            .DocumentAlias("stations")
            .Index(x => x.KeyHash, idx => idx.IsUnique = true)
            .Index(x => x.TenantSlug);

        options.Schema.For<ExternalNumberUse>()
            .MultiTenanted()
            .DocumentAlias("external_number_uses")
            .Index(x => x.Series)
            .Index(x => x.Number);

        options.Schema.For<Models.AuditEvent>()
            .SingleTenanted() // one global chain per tenant, kept as data like ApiKey.TenantSlug
            .DocumentAlias("audit_events")
            .Index(x => x.TenantSlug)
            .Index(x => x.CreatedAt)
            .Index(x => x.Action)
            .Index(x => x.ActorUserId)
            .Index(x => new { x.TenantSlug, x.CreatedAt }); // the RecordAsync "latest entry" lookup

        // Multi-tenancy registry (global documents — not tenant-scoped).
        options.Schema.For<Models.Tenant>()
            .SingleTenanted() // the tenant registry itself is global
            .DocumentAlias("tenants")
            .Index(x => x.Slug, idx => idx.IsUnique = true);
        // One row per claimed domain, keyed by the host, so the database refuses a second claim.
        // migrations/5.5.0/1280-tenant-domains.sql adds it to an existing database and backfills it.
        options.Schema.For<barakoCMS.Infrastructure.Multitenancy.TenantDomain>()
            .SingleTenanted() // a domain is claimed across tenants, so it is global
            .DocumentAlias("tenant_domains")
            // The lock for verify's read-then-write: the route reads a row, waits on DNS, then writes
            // it back, and the row version refuses the write if a claim change got in between.
            .UseOptimisticConcurrency(true)
            .Index(x => x.TenantSlug);
        options.Schema.For<Models.Membership>()
            .SingleTenanted() // maps global users to tenants — necessarily cross-tenant
            .DocumentAlias("memberships")
            .Index(x => x.UserId)
            .Index(x => x.TenantSlug)
            // One row per person per tenant. Two rows made the roles a member holds depend on which
            // one a read found first. migrations/4.7.0/membership-unique-user-tenant.sql adds it to
            // an existing database, under this name.
            .Index(x => new { x.UserId, x.TenantSlug }, idx =>
            {
                idx.IsUnique = true;
                idx.Name = MembershipUniqueIndex;
            });
    }

    private static void MapPasskeys(StoreOptions options)
    {
        options.Schema.For<PasskeyChallenge>()
            .SingleTenanted() // looked up by the hash of the challenge; the tenant it started in is kept as data
            .DocumentAlias("passkey_challenges")
            // Same reason MagicLinkToken has it. Two finishes naming one challenge must not both run.
            .UseOptimisticConcurrency(true)
            .Index(x => x.ExpiresAt);

        options.Schema.For<PasskeyCredential>()
            .SingleTenanted() // sign-in finds the credential by its id before the user is known
            .DocumentAlias("passkey_credentials")
            // Two sign-ins that move the signature counter must not overwrite each other.
            .UseOptimisticConcurrency(true)
            .Index(x => x.CredentialId, idx => idx.IsUnique = true)
            .Index(x => x.UserId)
            .Index(x => x.TenantSlug);
    }

    private static void MapAccounts(StoreOptions options)
    {
        options.Schema.For<Models.TenantAccount>()
            .SingleTenanted() // accounts sit above tenants, so they are global
            .DocumentAlias("accounts")
            .Index(x => x.Slug, idx => idx.IsUnique = true);
        options.Schema.For<Models.TenantAccountManager>()
            .SingleTenanted()
            .DocumentAlias("account_managers")
            .Index(x => x.UserId)
            .Index(x => new { x.AccountId, x.UserId }, idx =>
            {
                idx.IsUnique = true;
                idx.Name = AccountManagerUniqueIndex;
            });

        // Global on purpose: a definition shared by the tenants of an account has to be readable
        // from each of their partitions, which a conjoined document is not.
        options.Schema.For<Models.AccountContentType>()
            .SingleTenanted()
            .DocumentAlias("account_content_types")
            .UseOptimisticConcurrency(true)
            .Index(x => new { x.AccountId, x.Name }, idx => idx.IsUnique = true);
    }

    private static void MapApiKeysAndAccounts(StoreOptions options)
    {
        MapAccounts(options);
        MapPasskeys(options);
        MapApiKeyDocument(options);
        // A machine identity that API keys can act as. migrations/5.5.0/906-service-principals.sql
        // adds the table to an existing database.
        options.Schema.For<ServicePrincipal>()
            .SingleTenanted() // like the keys that point at it
            .DocumentAlias("service_principals")
            .UseOptimisticConcurrency(true) // two admins editing roles or disabling cannot overwrite each other
            .Index(x => x.TenantSlug);
    }

    private static void MapApiKeyDocument(StoreOptions options) =>
        options.Schema.For<ApiKey>()
            .SingleTenanted() // credentials are global, like users and tokens
            .DocumentAlias("api_keys")
            // A rotation reads the key and writes it back; this makes a revoke that lands between
            // the two fail the rotation instead of being overwritten.
            .UseOptimisticConcurrency(true)
            .Index(x => x.KeyHash, idx => idx.IsUnique = true) // hash lookup at auth time
            .Index(x => x.UserId)
            .Index(x => x.TenantSlug);

    /// <summary>
    /// Realtime topic notices, after commit, on this instance (see RealtimeEventListener), and the
    /// catalog of content type topics, which drops a tenant's cache when a type of it is saved.
    /// </summary>
    private static void AddRealtimeListeners(StoreOptions options, IServiceProvider sp)
    {
        options.Listeners.Add(new barakoCMS.Infrastructure.Realtime.RealtimeEventListener(
            sp.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<barakoCMS.Infrastructure.Realtime.RealtimeHub>>(),
            sp.GetRequiredService<barakoCMS.Infrastructure.Realtime.TopicRegistry>(),
            sp.GetRequiredService<barakoCMS.Infrastructure.Realtime.ContentTopicCatalog>(),
            () => sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<ILogger<barakoCMS.Infrastructure.Realtime.RealtimeEventListener>>()));
        options.Listeners.Add(sp.GetRequiredService<barakoCMS.Infrastructure.Realtime.ContentTopicCatalog>());
    }

    private static void AddContentStore(
        IServiceCollection services,
        IConfiguration configuration,
        IReadOnlyList<IBarakoModule> modules)
    {
        AddMartenStore(services, configuration, modules);
        KeepSlugKeyColumn(services);
    }

    private static void AddMartenStore(
        IServiceCollection services,
        IConfiguration configuration,
        IReadOnlyList<IBarakoModule> modules)
    {
        var developmentHost = barakoCMS.Infrastructure.Security.DevelopmentHost.Of(services);
        var connectionString = ResolveConnectionString(configuration, developmentHost);
        var marten = services.AddMarten((IServiceProvider sp) =>
        {
            var options = new StoreOptions();

            // Marten 9 flips several event-store defaults (QuickWithServerTimestamps append,
            // bigint event columns, advanced async tracking). Two of those imply schema
            // migrations, and production runs AutoCreate.CreateOnly, which refuses live
            // migrations by design; the daemon would break on first append instead. Keep the
            // V8 behaviour this upgrade was tested against, and adopt the new defaults
            // deliberately, with a migration step, not as a side effect of a version bump.
            options.RestoreV8Defaults();

            // Not part of the V8 contract worth keeping: V8 forwarded Npgsql's internal
            // logger, which is pure noise next to Marten's own structured logs.
            options.DisableNpgsqlLogging = true;

            options.Connection(connectionString);

            // Schema management. Marten's default (CreateOrUpdate) attempts a migration whenever a
            // write finds the schema out of date — so a schema mismatch surfaces as random 500s on
            // user requests, in a loop, since the failed migration is retried every write. That is
            // how a single→conjoined event-tenancy change (which is NOT a safe live migration) took
            // down content creation on a live instance.
            //
            // Production uses CreateOnly (Marten's recommended prod setting): it creates missing
            // objects — so a fresh database and any document type not explicitly registered below
            // still work — but NEVER updates or drops an existing object, so it can't attempt the
            // failing live migration. None is too strict: it requires every document type to be
            // pre-registered and can't stand up a fresh database. Development keeps CreateOrUpdate for
            // a frictionless local loop. NOTE: changing Events.TenancyStyle on an existing store is
            // still not auto-migratable — it requires an event-store rebuild, never a live migration.
            options.AutoCreateSchemaObjects = developmentHost
                ? JasperFx.AutoCreate.CreateOrUpdate
                : JasperFx.AutoCreate.CreateOnly;

            // Every `object`-typed JSON value (content Data bags, permission Conditions, audit
            // Metadata, workflow parameters) goes through ObjectJsonConverter so fractional numbers
            // land as decimal instead of double, and nested values are plain CLR types at every depth
            // rather than raw JsonElement. See that converter for the two real bugs this prevents.
            options.UseSystemTextJsonForSerialization(configure: json =>
            {
                json.Converters.Add(new barakoCMS.Infrastructure.Serialization.ObjectJsonConverter());
            });

            // Conjoined multi-tenancy: every document and event stream is tagged with a tenant id and
            // auto-filtered by the session's tenant. Global identity/registry docs opt out below.
            options.Policies.AllDocumentsAreMultiTenanted();
            options.Events.TenancyStyle = JasperFx.MultiTenancy.TenancyStyle.Conjoined;

            // Each event keeps the correlation id of the request that wrote it, the traceparent of
            // the span that did, and its envelope headers. Columns on mt_events and arguments on the
            // declared mt_quick_append_events, so a database that already exists takes
            // migrations/4.6.0/event-correlation-metadata.sql and migrations/5.1.0/event-headers.sql
            // before this build starts. An event stored before the columns existed reads them as null.
            ConfigureEventEnvelope(options, configuration);

            // Postgres enforces the tenant filter too, when a deployment has been set up for it.
            // Off by default, because turning it on is not a setting change: it needs the app to
            // connect as a role that is not the table owner's superuser, and that is a connection
            // string and an ops step. See docs/tenancy-at-the-database.md and
            // DatabaseTenancy.AssertUsableAsync, which refuses to start rather than let this be on
            // and inert.
            if (configuration.GetValue(barakoCMS.Infrastructure.Multitenancy.DatabaseTenancy.EnabledKey, false))
            {
                options.UseRowLevelSecurity();
            }

            MapContentDocuments(options);
            MapIdentityAndSettingsDocuments(options);
            MapTenantScopedDocuments(options, configuration);
            MapMissedWorkflowTriggers(options);
            options.Schema.For<barakoCMS.Data.SeedMarker>().SingleTenanted().DocumentAlias("seed_markers");

            MapGlobalDocuments(options);

            options.Projections.Add(new WorkflowProjection(sp), JasperFx.Events.Projections.ProjectionLifecycle.Async);

            AddCommitListeners(options, sp);

            // What goes in the correlation and causation columns is decided here, for every session
            // of the store and not only the scoped one: Marten's own default is the raw parent id of
            // the current span, which is the caller's header as sent.
            options.Listeners.Add(new barakoCMS.Infrastructure.Tracing.EventOriginListener());

            // Each module registers its own document types through a surface that only accepts
            // types it ships.
            foreach (var module in modules)
            {
                module.ConfigureSchema(new ModuleSchema(options, module, sp.GetRequiredService<TenantDocumentCatalog>()));
            }

            AddCounterTables(options);

            return options;
        })
        .BuildSessionsWith<barakoCMS.Infrastructure.Multitenancy.TenantSessionFactory>(Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped)
        // HotCold, not Solo. Solo assumes there is never more than one node, and every node that
        // starts under it runs every projection. Two instances therefore both process the same
        // events, and WorkflowProjection has external side effects: an email, an SMS, a webhook, a
        // created task. Scaling out sent every one of them twice.
        //
        // HotCold takes a Postgres advisory lock per projection so exactly one process runs each.
        .AddAsyncDaemon(JasperFx.Events.Daemon.DaemonMode.HotCold);
        if (barakoCMS.Infrastructure.Jobs.WolverineJobs.IsEnabled(configuration))
            barakoCMS.Infrastructure.Jobs.WolverineJobs.IntegrateDurableWork(marten);
        // Schema is applied explicitly at startup via host.ApplyMartenSchemaAsync() (below), called
        // BEFORE the data seeders run. ApplyAllDatabaseChangesOnStartup() can't be used here: it
        // registers a hosted service that runs during app.Run(), but the seeders run before that, so
        // with CreateOnly's no-on-demand-DDL they'd hit tables that don't exist yet on a fresh
        // database.
    }

    /// <summary>
    /// Marten cannot declare the generated columns, so the content table is told to keep them as the
    /// store is built, before anything can apply the schema through that store.
    /// </summary>
    private static void KeepSlugKeyColumn(IServiceCollection services)
    {
        var registered = services.Last(d => d.ServiceType == typeof(IDocumentStore) && !d.IsKeyedService);
        var build = registered.ImplementationFactory
            ?? throw new InvalidOperationException("Marten no longer registers IDocumentStore with a factory.");
        services[services.IndexOf(registered)] = ServiceDescriptor.Singleton<IDocumentStore>(sp =>
        {
            var store = (IDocumentStore)build(sp);
            barakoCMS.Infrastructure.Schema.SlugKey.KeepColumn(store);
            return store;
        });
    }

    private static void AddOutboundHttp(IServiceCollection services, IConfiguration configuration)
    {
        // AllowAutoRedirect defaults to true, and WebhookAction validates only the URL it was given.
        // A webhook target that answers 302 Location: http://169.254.169.254/... was therefore
        // followed to the metadata service with the block list never consulted for that address:
        // the SSRF guard covered the first hop only. That needs no DNS control and no race, unlike
        // the rebinding in #258, and works on the first attempt.
        //
        // A webhook receiver has no legitimate reason to redirect a delivery. If one is ever wanted,
        // the target has to go back through the guard before it is followed, never by the handler on
        // its own.
        //
        // The connect callback is the rest of it. Checking a host and then letting the handler
        // resolve the name again left the check describing one address and the connection going to
        // another (#258). The guard resolves once and opens the socket to an address that answer
        // survived, so the pre-flight check in WebhookAction is now an early refusal rather than the
        // thing standing between a workflow and the metadata service.
        // Webhooks:AllowedHosts names receivers on the same network. See docs/webhooks.md.
        services.AddSingleton(sp => new barakoCMS.Infrastructure.Http.OutboundAddressGuard(
            allowedHosts: barakoCMS.Infrastructure.Http.OutboundAddressGuard.AllowedHostsFrom(
                configuration,
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("barakoCMS.Webhooks"))));
        // A proxy would resolve and connect to the target itself, so the guard would be inspecting
        // the hop to the proxy rather than the destination. Off unless an operator says otherwise,
        // because a system proxy can arrive from an environment variable nobody chose.
        var allowWebhookProxy = configuration.GetValue("Webhooks:AllowProxy", false);

        // The retry inside one attempt, checked here against the leases so a host whose settings
        // could outlast them never starts. See OutboundResilienceOptions.
        var outbound = barakoCMS.Infrastructure.Http.OutboundResilienceOptions.FromConfiguration(configuration);
        outbound.Validate(barakoCMS.Infrastructure.Jobs.JobOptions.FromConfiguration(configuration).LeaseSeconds);
        services.AddSingleton(new barakoCMS.Infrastructure.Http.OutboundResilience(outbound));

        services.AddHttpClient(HttpClientNames.ExternalApi)
                .ConfigurePrimaryHttpMessageHandler(sp => barakoCMS.Infrastructure.Http.OutboundHttpHandler.Create(
                    sp.GetRequiredService<barakoCMS.Infrastructure.Http.OutboundAddressGuard>(),
                    allowWebhookProxy))
                .AddHttpMessageHandler(sp => new barakoCMS.Infrastructure.Http.OutboundResilienceHandler(
                    sp.GetRequiredService<barakoCMS.Infrastructure.Http.OutboundResilience>(),
                    sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()))
                // Above the retry budget, so the client's own timeout never cuts the tries short; it
                // bounds a buffered body only; a read made after the headers has to bound itself.
                .ConfigureHttpClient(client => client.Timeout = outbound.ClientTimeout);
    }

    private static void AddContentServices(IServiceCollection services)
    {
        // Defaults registered with TryAdd so an opted-in module or the host can substitute a real
        // provider (e.g. an email provider module) without being clobbered by these mocks.
        services.TryAddScoped<barakoCMS.Core.Interfaces.IEmailService, barakoCMS.Infrastructure.Services.MockEmailService>();
        services.TryAddScoped<barakoCMS.Core.Interfaces.IInboundWebhookVerifier, barakoCMS.Infrastructure.Services.InboundWebhookVerifier>();
        services.TryAddScoped<barakoCMS.Core.Interfaces.ISmsService, barakoCMS.Infrastructure.Services.MockSmsService>();
        services.TryAddScoped<barakoCMS.Core.Interfaces.IFileStore, barakoCMS.Infrastructure.Services.NoFileStore>();
        services.AddScoped<barakoCMS.Core.Interfaces.ISensitivityService, barakoCMS.Infrastructure.Services.SensitivityService>();
        services.AddScoped<barakoCMS.Features.Screens.ScreenRules>();
        services.AddScoped<barakoCMS.Features.Screens.ScreenReader>();
        services.AddScoped<barakoCMS.Features.Screens.ScreenTileSources>();
        services.AddScoped<barakoCMS.Features.Screens.Tile.ModuleTileRun>();
        services.TryAddSingleton(barakoCMS.Features.Screens.ScreenTileSourceLimits.Default);
        services.TryAddSingleton<barakoCMS.Features.Screens.ScreenTileStrays>();
        services.AddScoped<barakoCMS.Features.Modules.ModuleScreenAccess>();
        services.AddScoped<barakoCMS.Core.Interfaces.IContentSourcingPolicy, barakoCMS.Infrastructure.Services.ContentSourcingPolicyService>();
        // The public projection, so a module serving its own anonymous route does not hold a second
        // copy of the published/sensitivity/opt-in/field-allowlist checks.
        services.AddScoped<barakoCMS.Core.Interfaces.IPublicContentProjector, barakoCMS.Infrastructure.Services.PublicContentProjector>();
        // The delivery filters, so a module's anonymous route over content refuses the same fields
        // the core list refuses and binds its values the same way.
        services.AddScoped<barakoCMS.Core.Interfaces.IPublicContentFilterParser, barakoCMS.Infrastructure.Services.PublicContentFilterParser>();
        // Constructed by hand rather than by type, so the configuration-reading constructor is the
        // one that runs. Both constructors are satisfiable from the container and the selection would
        // otherwise be a container detail, which is how EventSourcing:DocumentTypesAppend would end
        // up being a setting nothing reads.
        services.AddScoped<barakoCMS.Core.Interfaces.IEventEnvelopeContext, barakoCMS.Infrastructure.Envelope.EventEnvelopeContext>();
        services.AddScoped<barakoCMS.Infrastructure.Envelope.IBranchMembership, barakoCMS.Infrastructure.Envelope.BranchMembership>();
        services.AddScoped<barakoCMS.Infrastructure.Services.IBranchScopeGuard, barakoCMS.Infrastructure.Services.BranchScopeGuard>();
        services.AddScoped<barakoCMS.Infrastructure.Envelope.IBranchCodes, barakoCMS.Infrastructure.Envelope.BranchCodes>();
        services.AddSingleton<barakoCMS.Core.Interfaces.IOriginSequence>(_ =>
            new barakoCMS.Infrastructure.Envelope.OriginSequence(
                new barakoCMS.Infrastructure.Numbering.GaplessNumberAllocator(TimeProvider.System)));
        services.AddScoped<barakoCMS.Core.Interfaces.IContentWriter>(sp =>
            new barakoCMS.Infrastructure.Services.ContentWriter(
                sp.GetRequiredService<IDocumentSession>(),
                sp.GetRequiredService<barakoCMS.Core.Interfaces.IContentSourcingPolicy>(),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.BatchTransaction>(),
                sp.GetRequiredService<ILogger<barakoCMS.Infrastructure.Services.ContentWriter>>()));
        services.AddScoped<barakoCMS.Core.Interfaces.IContentReader>(sp =>
            new barakoCMS.Core.Interfaces.SessionContentReader(sp.GetRequiredService<IQuerySession>()));
        services.AddScoped<barakoCMS.Infrastructure.Services.IContentRebuilder, barakoCMS.Infrastructure.Services.ContentRebuilder>();
        // Runs any per-content-type domain rules a module registered (IContentLifecycleHook), so a
        // domain with real invariants can still be modelled as ordinary content.
        services.AddScoped<barakoCMS.Infrastructure.Services.IContentLifecycleRunner, barakoCMS.Infrastructure.Services.ContentLifecycleRunner>();
        // An email template may not declare a dataset over fields its saver cannot read.
        services.AddScoped<barakoCMS.Core.Interfaces.IContentLifecycleHook, barakoCMS.Features.EmailTemplates.DatasetRightsHook>();
        services.AddScoped<barakoCMS.Core.Interfaces.IContentTransitioner, barakoCMS.Infrastructure.Services.ContentTransitioner>();
    }

    private static void AddErasureAndPolicyChecks(IServiceCollection services, IConfiguration configuration)
    {
        // Erasure policy. Validated here rather than at first use: the failure being guarded against
        // is an operator believing a mode is in force when it is not, and startup is the only moment
        // that belief is cheap to correct. See DECISIONS.md D9.
        var erasure = barakoCMS.Infrastructure.Erasure.ErasureOptions.FromConfiguration(configuration);
        erasure.Validate();

        // Sensitivity mode, validated for the same reason as erasure above. All is declared but not
        // implemented: SensitivityService branches on Off and nothing else, so a deployment that
        // asks for strict lockdown gets SensitiveOnly and a clean startup. Refused here rather than
        // served inert, because the operator who sets it is the one who needs it.
        barakoCMS.Infrastructure.Services.SensitivityService.ValidateMode(configuration);

        // Tenancy mode, validated for the same reason: an operator who set Multi and mistyped it
        // would otherwise run a deployment that serves unregistered slugs while believing it
        // refuses them. Read here only to refuse; the instance in use is registered further down.
        barakoCMS.Infrastructure.Multitenancy.TenancyOptions.FromConfiguration(configuration);

        // Connectors hold live third-party credentials, so a key that is present and wrong is
        // refused before the host is built rather than at the first send. An absent key is not an
        // error: it means the feature is off, and the endpoints say so with the setting named.
        barakoCMS.Infrastructure.Connectors.ConnectorOptions.FromConfiguration(configuration).Validate(configuration);

        // A key ring that is ambiguous or weak is refused here too, rather than at the first value
        // somebody stores or reads.
        foreach (var section in new[] { "Secrets", "Mfa", "Connectors" })
        {
            barakoCMS.Infrastructure.Security.KeyRing.FromConfiguration(configuration, section, legacyMaterial: null, prefixUnkeyedWrites: false);
        }
        services.AddSingleton(erasure);
        services.AddScoped<barakoCMS.Infrastructure.Erasure.IContentEraser, barakoCMS.Infrastructure.Erasure.ContentEraser>();
        services.AddScoped<barakoCMS.Core.Interfaces.IContentErasureCascade, barakoCMS.Infrastructure.Erasure.WorkflowErasureCascade>();
    }

    private static void AddOtpAndEmailVerification(IServiceCollection services, IConfiguration configuration)
    {
        // TryAdd here and for the email verification and settings services, so a module that
        // registers its own wins (#697).
        services.TryAddScoped<barakoCMS.Core.Interfaces.IOtpService, barakoCMS.Infrastructure.Services.OtpService>();

        // Email verification for self-registration. Validated at startup for the same reason erasure
        // is: an operator who turned verification off has to have said so, because the failure is a
        // deployment that believes registration proves an address while it does not. See
        // DECISIONS.md D10.
        var emailVerification = barakoCMS.Infrastructure.Auth.EmailVerificationOptions.FromConfiguration(configuration);
        emailVerification.Validate();
        services.AddSingleton(emailVerification);
        services.TryAddScoped<barakoCMS.Core.Interfaces.IEmailVerificationService,
                              barakoCMS.Infrastructure.Services.EmailVerificationService>();
    }

    private static void AddSecretProtection(IServiceCollection services)
    {
        // MFA (TOTP): secret protection (AES-GCM) + enrollment/verification.
        services.AddSingleton<barakoCMS.Infrastructure.Auth.Mfa.IMfaSecretProtector, barakoCMS.Infrastructure.Auth.Mfa.MfaSecretProtector>();
        services.AddSingleton<barakoCMS.Infrastructure.Security.ISecretProtector, barakoCMS.Infrastructure.Security.SecretProtector>();
        services.TryAddScoped<barakoCMS.Core.Interfaces.IEmailSettingsProvider, barakoCMS.Infrastructure.Services.EmailSettingsProvider>();
        services.TryAddScoped<barakoCMS.Core.Interfaces.ITenantSettings, barakoCMS.Infrastructure.Services.TenantSettingsResolver>();
        services.TryAddScoped<barakoCMS.Infrastructure.Caching.Purge.CdnPurgeResolver>();
        barakoCMS.Infrastructure.Caching.Purge.CdnPurgeRegistration.AddCdnPurgeOnCommit(services);
    }

    private static void AddConnectorServices(IServiceCollection services)
    {
        services.AddSingleton<barakoCMS.Infrastructure.Connectors.IConnectorSecretProtector, barakoCMS.Infrastructure.Connectors.ConnectorSecretProtector>();
        services.AddSingleton(new barakoCMS.Infrastructure.Connectors.ConnectorTokenCache(TimeProvider.System));
        services.AddSingleton<barakoCMS.Infrastructure.Connectors.IConnectorDeliveryLog, barakoCMS.Infrastructure.Connectors.ConnectorDeliveryLog>();
        services.AddScoped<barakoCMS.Infrastructure.Connectors.IConnectorSender, barakoCMS.Infrastructure.Connectors.ConnectorSender>();
        services.AddScoped<barakoCMS.Infrastructure.Connectors.IRequestComposer, barakoCMS.Infrastructure.Connectors.RequestComposer>();
        services.AddScoped<barakoCMS.Infrastructure.Connectors.QueryRunner>();
        services.AddScoped<barakoCMS.Infrastructure.Connectors.IQueryRunner>(sp => sp.GetRequiredService<barakoCMS.Infrastructure.Connectors.QueryRunner>());
        services.AddScoped<barakoCMS.Infrastructure.Connectors.IContextQueryRunner>(sp => sp.GetRequiredService<barakoCMS.Infrastructure.Connectors.QueryRunner>());
        // The same class as the sender above, registered again under the interface that hands back a
        // response body. One outbound path, one address guard, one place credentials are attached.
        services.AddScoped<barakoCMS.Infrastructure.Connectors.IConnectorFetcher, barakoCMS.Infrastructure.Connectors.ConnectorSender>();
        services.AddScoped<barakoCMS.Infrastructure.Sync.ICollectionSyncRunner, barakoCMS.Infrastructure.Sync.CollectionSyncRunner>();
    }

    private static void AddWorkflowRunner(IServiceCollection services)
    {
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowRunQueue, barakoCMS.Features.Workflows.WorkflowRunQueue>();
        services.AddSingleton(sp => new barakoCMS.Features.Workflows.WorkflowTriggerRegistry(sp.GetServices<IBarakoModule>()));
        services.AddScoped<barakoCMS.Core.Interfaces.IWorkflowTriggers, barakoCMS.Features.Workflows.WorkflowTriggerSource>();
        services.AddSingleton<barakoCMS.Features.Workflows.IWorkflowExecutor, barakoCMS.Features.Workflows.BuiltInWorkflowExecutor>();
        services.AddSingleton<barakoCMS.Features.Workflows.WorkflowExecutors>();
        services.AddHostedService<barakoCMS.Features.Workflows.WorkflowRunner>();
    }

    private static void AddContentEvents(IServiceCollection services)
    {
        // GET /api/public/events. The options resolve the container's configuration at first use
        // rather than the one passed in here, so a host that layers settings on after this call
        // (the test fixtures do) is read as configured.
        services.AddSingleton<barakoCMS.Features.Public.Events.ContentChangeBroadcaster>();
        services.AddSingleton<barakoCMS.Features.Public.Events.ContentChangeBus>();
        services.AddHostedService(sp => sp.GetRequiredService<barakoCMS.Features.Public.Events.ContentChangeBus>());
        services.AddSingleton<barakoCMS.Infrastructure.Multitenancy.PrivateSiteCache>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<barakoCMS.Core.Interfaces.ISignedLinkService>(sp => new barakoCMS.Infrastructure.Links.SignedLinkService(
            sp.GetRequiredService<IDocumentSession>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<barakoCMS.Infrastructure.Auth.JwtKeyFallback>() ?? barakoCMS.Infrastructure.Auth.JwtKeyFallback.None));
        services.AddSingleton<barakoCMS.Core.Interfaces.INumberAllocator, barakoCMS.Infrastructure.Numbering.GaplessNumberAllocator>();
        services.AddSingleton<barakoCMS.Infrastructure.Numbering.SequenceNumberAllocator>();
        services.AddSingleton<barakoCMS.Infrastructure.Numbering.HiLoNumberAllocator>();
        services.AddSingleton<barakoCMS.Core.Interfaces.INumberStrategies, barakoCMS.Infrastructure.Numbering.NumberStrategies>();
        services.AddSingleton<barakoCMS.Core.Interfaces.IExternalNumberLedger, barakoCMS.Infrastructure.Numbering.ExternalNumberLedger>();
        services.AddSingleton(sp => barakoCMS.Features.Public.Events.ContentEventsOptions.FromConfiguration(
            sp.GetRequiredService<IConfiguration>()));
    }

    private static void MapMissedWorkflowTriggers(StoreOptions options) =>
        options.Schema.For<barakoCMS.Features.Workflows.MissedWorkflowTrigger>()
            .MultiTenanted()
            .DocumentAlias("workflow_missed_triggers");

    /// <summary>
    /// Document types that used to be created on first use. Registered so the startup apply creates
    /// their tables, because two requests creating the same table at once fail on 42710 or 42P07.
    /// No alias, so the tables keep the names they were created under.
    /// </summary>
    private static void MapOnDemandDocuments(StoreOptions options)
    {
        options.Schema.For<BlockBinding>().MultiTenanted();
        options.Schema.For<BlockPreset>().MultiTenanted();
        options.Schema.For<BlockSchema>().MultiTenanted();
        options.Schema.For<UserGroup>().MultiTenanted();
        options.Schema.For<WorkflowDefinition>().MultiTenanted();
        // Stored by the workflow debugger with no registration, so it was in no list of the stored types.
        options.Schema.For<WorkflowExecutionLog>().MultiTenanted();
    }

    private static void MapPendingCdnPurges(StoreOptions options) =>
        options.Schema.For<barakoCMS.Infrastructure.Caching.Purge.PendingCdnPurge>()
            .MultiTenanted()
            .DocumentAlias("pending_cdn_purges")
            // Two nodes sweeping together must not send the same rows. The second claim is refused by the version.
            .UseOptimisticConcurrency(true);

    private static void MapPendingBuilds(StoreOptions options) =>
        options.Schema.For<PendingBuild>()
            .MultiTenanted()
            .DocumentAlias("pending_builds")
            // Claiming a due row is a read, a check and a write, and two nodes sweeping together
            // must not both fire the hook. The second save is refused by the version.
            .UseOptimisticConcurrency(true)
            .Index(x => x.FireAt);

    /// <summary>Gapless number counters (#584).</summary>
    private static void AddCounterTables(StoreOptions options)
    {
        options.Storage.ExtendedSchemaObjects.Add(
            barakoCMS.Infrastructure.Numbering.NumberCounterTable.Build(options.DatabaseSchemaName));
    }

    private static void AddRetentionServices(IServiceCollection services)
    {
        services.AddHostedService<barakoCMS.Features.Workflows.WorkflowRunRetentionService>();
        services.AddHostedService<barakoCMS.Features.Workflows.WorkflowCredentialMigrationService>();
        services.AddHostedService<barakoCMS.Infrastructure.Security.SecretRewrapService>();
        services.AddHostedService<barakoCMS.Infrastructure.Services.StoredValidationRulesNotice>();
        services.AddHostedService<barakoCMS.Infrastructure.Services.StoredReferenceConditionsNotice>();
        services.AddHostedService<barakoCMS.Infrastructure.Services.StoredKubernetesSettingNotice>();
        services.AddHostedService<barakoCMS.Features.Workflows.WorkflowExecutionLogRedactionService>();
        services.AddHostedService<barakoCMS.Features.WebhookDeliveries.WebhookDeliveryRetentionService>();
        services.AddHostedService<barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitionService>();
        services.AddHostedService<barakoCMS.Features.Workflows.Outbox.OutboxSender>();
        services.AddHostedService<barakoCMS.Infrastructure.Jobs.JobDeadLetterRetentionService>();
        services.AddHostedService<barakoCMS.Infrastructure.Services.IdempotencyRetentionService>();
        services.AddHostedService<barakoCMS.Infrastructure.Retention.DeletedObjectRetentionService>();
    }

    private static void AddMfaAndDeviceTrust(IServiceCollection services)
    {
        services.AddScoped<barakoCMS.Infrastructure.Auth.Mfa.IMfaService, barakoCMS.Infrastructure.Auth.Mfa.MfaService>();
        services.AddSingleton<barakoCMS.Infrastructure.Security.IPublicBaseUrl, barakoCMS.Infrastructure.Security.CanonicalPublicBaseUrl>();
        // Device trust is opt-in: the default gate does nothing. The DeviceTrust module overrides it.
        services.TryAddScoped<barakoCMS.Core.Interfaces.IDeviceGate, barakoCMS.Core.Interfaces.NoopDeviceGate>();
        // Modules have registered by now. A sign-in a renderer completes is judged as its visitor's device.
        barakoCMS.Infrastructure.Security.RendererAwareDeviceGate.Add(services);
    }

    private static void AddTenancyAndConfiguration(IServiceCollection services, IConfiguration configuration)
    {
        // Per-request tenant, resolved from a registered custom domain or the subdomain by
        // TenantResolutionMiddleware.
        services.AddScoped<barakoCMS.Infrastructure.Multitenancy.TenantContext>();
        services.AddScoped<barakoCMS.Infrastructure.Multitenancy.BatchTransaction>();
        // Singleton because the domain map is cached and read on every request; a scoped source
        // would rebuild the cache lookup per request for no benefit.
        services.AddSingleton<barakoCMS.Infrastructure.Multitenancy.ITenantDomainSource,
                              barakoCMS.Infrastructure.Multitenancy.TenantDomainSource>();
        // The real DNS check, replaceable: a test or a host that resolves some other way registers
        // its own before this runs.
        services.TryAddSingleton<barakoCMS.Infrastructure.Multitenancy.IDomainDnsChecker>(
            _ => new barakoCMS.Infrastructure.Multitenancy.DnsClientDomainChecker());
        services.Configure<barakoCMS.Infrastructure.Multitenancy.MultitenancyOptions>(
            configuration.GetSection(barakoCMS.Infrastructure.Multitenancy.MultitenancyOptions.SectionName));

        // Built once, from the host's final configuration. AddErasureAndPolicyChecks has already
        // refused a value that is not a mode.
        services.AddSingleton(sp => barakoCMS.Infrastructure.Multitenancy.TenancyOptions.FromConfiguration(
            sp.GetRequiredService<IConfiguration>()));

        services.AddScoped<barakoCMS.Infrastructure.Services.IConfigurationService, barakoCMS.Infrastructure.Services.ConfigurationService>();
    }

    private static void AddWorkflowActions(IServiceCollection services)
    {
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.EmailAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.SmsAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.WebhookAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.BuildHookAction>();
        services.AddHostedService<barakoCMS.Features.Workflows.Actions.BuildHookSweepService>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.CreateTaskAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.PublishAction>();
        services.AddScoped<barakoCMS.Features.Workflows.Outbox.OutboxStaging>();
        services.AddSingleton<barakoCMS.Features.Workflows.Outbox.IOutboxTransport, barakoCMS.Features.Workflows.Outbox.SignedHttpOutboxTransport>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.UpdateFieldAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.CreateEntryAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.CreateContentAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.TransitionAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.RequestAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.QueryAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.ForEachAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.ConditionalAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.WaitAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowAction, barakoCMS.Features.Workflows.Actions.DecisionAction>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowWaitTrigger, barakoCMS.Features.Workflows.EntryStateWaitTrigger>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowWaitTrigger, barakoCMS.Features.Workflows.EntryFieldWaitTrigger>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowWaitTrigger, barakoCMS.Features.Workflows.ActionLinkWaitTrigger>();
        services.AddScoped<barakoCMS.Features.Workflows.IWorkflowWaitTrigger, barakoCMS.Features.Workflows.PollWaitTrigger>();
        services.AddScoped<barakoCMS.Features.Workflows.WorkflowWaits>();
        services.AddScoped<barakoCMS.Features.Workflows.Callbacks.Receive.CallbackReceiver>();
        services.AddScoped<barakoCMS.Core.Interfaces.IWorkflowWaits>(sp => sp.GetRequiredService<barakoCMS.Features.Workflows.WorkflowWaits>());
        services.AddSingleton(sp => new barakoCMS.Features.Workflows.WorkflowActionRegistrations(services, sp));

        // The actions a scope can build, with one that throws left out (#1111). The registry takes
        // them from here rather than from IEnumerable<IWorkflowAction>, which fails as a whole when
        // one action cannot be built.
        services.AddScoped(barakoCMS.Features.Workflows.WorkflowActionSet.ForScope);
    }

    private static void AddWorkflowTooling(IServiceCollection services)
    {
        services.AddScoped<IWorkflowPluginRegistry>(sp => new WorkflowPluginRegistry(
            sp.GetRequiredService<barakoCMS.Features.Workflows.WorkflowActionSet>().Actions ?? []));
        services.AddScoped<IWorkflowSchemaValidator>(sp => new WorkflowSchemaValidator(
            sp.GetRequiredService<IWorkflowPluginRegistry>(),
            sp.GetRequiredService<Marten.IQuerySession>(),
            sp.GetService<IConfiguration>(),
            sp.GetRequiredService<barakoCMS.Features.Workflows.WorkflowTriggerRegistry>(),
            sp.GetRequiredService<barakoCMS.Features.Workflows.WorkflowExecutors>(),
            sp.GetServices<barakoCMS.Features.Workflows.IWorkflowWaitTrigger>()));
        services.AddScoped<barakoCMS.Infrastructure.Services.ActionLinkTokenIssuer>();
        services.AddScoped<ITemplateVariableExtractor>(sp => new TemplateVariableExtractor(
            sp.GetRequiredService<Marten.IDocumentSession>(),
            sp.GetService<barakoCMS.Infrastructure.Services.IPermissionResolver>(),
            sp.GetService<barakoCMS.Core.Interfaces.ISensitivityService>(),
            sp.GetService<IConfiguration>())
        {
            ActionLinks = sp.GetService<barakoCMS.Infrastructure.Services.ActionLinkTokenIssuer>(),
            Queries = sp.GetService<barakoCMS.Infrastructure.Connectors.IContextQueryRunner>(),
            Log = sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger<barakoCMS.Infrastructure.Services.TemplateVariableExtractor>(),
        });
        services.AddScoped<IWorkflowDebugger, WorkflowDebugger>();
    }

    /// <summary>
    /// The config engine and the core's sections. A module adds its own section by registering an
    /// <see cref="barakoCMS.Core.Interfaces.IConfigProvider"/> the same way, scoped.
    /// </summary>
    private static void AddConfigEngine(IServiceCollection services)
    {
        services.AddScoped<barakoCMS.Features.Config.ConfigEngine>();
        services.AddSingleton(sp => barakoCMS.Features.Config.Test.ConfigTestRouteOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<barakoCMS.Features.Config.Test.ConfigTestStrays>();
        services.AddSingleton<barakoCMS.Features.Config.Test.ConfigTestRunner>();
        services.AddSingleton<barakoCMS.Infrastructure.Security.ConfigTestQuota>();
        services.AddScoped<barakoCMS.Features.Config.Test.ConfigTestRun>();
        services.AddScoped<barakoCMS.Features.Config.Test.RequiredTests>();
        services.AddScoped<barakoCMS.Features.Config.Packages.PackageUpgrade>();
        services.AddScoped<barakoCMS.Features.Config.Packages.PackageInstaller>();
        services.AddHostedService<barakoCMS.Features.Config.ConfigSectionCheck>();
        services.AddHostedService<barakoCMS.Features.Config.SelfTransitionConfigCheck>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.ContentType.ContentTypeConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Numbering.NumberingConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Roles.RoleConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Roles.PermissionRuleConfigProvider>();
        services.AddScoped<barakoCMS.Features.Queries.ConfigQueryScope>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Queries.QueryConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Workflows.WorkflowConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Screens.ScreenConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Connectors.ConnectorConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Site.SiteSettingsConfigProvider>();
        services.AddScoped<barakoCMS.Core.Interfaces.IConfigProvider, barakoCMS.Features.Config.TestCases.TestCaseConfigProvider>();
        services.AddHostedService<barakoCMS.Features.Config.TestCases.ConfigTestOptionsCheck>();
    }

    private static void AddValidationAndMonitoring(IServiceCollection services)
    {
        services.AddScoped<IContentValidatorService, ContentValidatorService>();
        services.AddScoped<IContentCreator, ContentCreator>();
        services.AddScoped<IContentBatchRunner, ContentBatchRunner>();
        services.AddScoped<barakoCMS.Core.Interfaces.IRuleEngine, barakoCMS.Infrastructure.Rules.RuleEngine>();
        services.AddScoped<IContentTypeValidatorService, ContentTypeValidatorService>();
        // One scanner per kind of thing a lifecycle edit can break. The route and its dry run run them all.
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleEntryScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.LifecycleWorkflows>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleRoleScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleRuleScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleUniquenessScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleWorkflowTriggerScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleWorkflowActionScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleWorkflowRunScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleScheduleScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleTemplateLinkScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.ILifecycleScanner, barakoCMS.Infrastructure.Services.LifecycleModuleScanner>();
        services.AddScoped<barakoCMS.Infrastructure.Services.LifecycleEditChecks>();
        services.AddScoped<barakoCMS.Features.ContentType.Blueprints.BlueprintCatalog>();
        services.AddSingleton<IMetricsService, MetricsService>();
        // IBackupService and BackupService were removed in 4.0. Both were registered here and
        // called by nothing, repo-wide, so reading the codebase suggested the application backed
        // itself up. It did not: backup is scripts/backup-cron.sh, run by the deployment, and
        // restore is scripts/restore-check.sh's procedure. A registered service that claims a
        // capability nothing invokes is worse than no service, because it stops people looking.
    }

    private static void AddGlobalProcessors(IServiceCollection services)
    {
        // Holds a token that still has to enroll in MFA to the setup endpoints. First, so it runs
        // before every other gate.
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Auth.Mfa.MfaEnrollmentProcessor>();

        // Confines API-key callers to the content surface and enforces their scopes. A no-op for JWT
        // callers (they carry no scope claims).
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Auth.ApiKeyScopeProcessor>();

        // Confines station keys to endpoints that opt in with Definition.AllowStations(). Before the
        // capability gate, so a station never reaches it on a closed endpoint.
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Auth.Stations.StationScopeProcessor>();

        // Enforces the capability an endpoint declares with Definition.RequireCapability(...). A
        // no-op for endpoints that still gate on Roles(...).
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Auth.CapabilityGateProcessor>();

        // Needs a valid X-Step-Up token on endpoints marked Definition.RequireStepUp(). After the
        // capability gate, so a caller without the capability hears that first.
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Auth.Mfa.StepUpProcessor>();

        // Refuses an edit to a type's definition while a field change runs on it. After every gate.
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Jobs.FieldChangeGateProcessor>();

        // The names those gates ask for, read off the routing table. GET /api/capabilities lists it
        // and a role write checks against it.
        services.AddSingleton<barakoCMS.Infrastructure.Auth.CapabilityVocabulary>();
        services.AddScoped<barakoCMS.Core.Interfaces.ICallerCapabilities, barakoCMS.Infrastructure.Auth.CallerCapabilities>();
        services.AddSingleton<barakoCMS.Core.Interfaces.ICapabilityResolver, barakoCMS.Infrastructure.Auth.CapabilityResolver>();
        services.AddSingleton<barakoCMS.Modules.INeedsYouSource, barakoCMS.Features.Overview.NeedsYouSource>();

        // Published entries, the first data source a page block can bind to (#1257).
        services.AddSingleton<barakoCMS.Core.Interfaces.IBlockDataSource, barakoCMS.Features.Blocks.EntriesDataSource>();
        services.AddSingleton<barakoCMS.Core.Interfaces.BlockDataSources>();
        services.AddSingleton(sp => new barakoCMS.Infrastructure.Realtime.TopicRegistry(sp.GetServices<IBarakoModule>()));
        services.AddSingleton(sp => new barakoCMS.Infrastructure.Realtime.ContentTopicCatalog(
            () => sp.GetRequiredService<IDocumentStore>()));
        services.AddSignalR();
        services.AddSingleton<barakoCMS.Infrastructure.Realtime.IHighWaterMark, barakoCMS.Infrastructure.Realtime.MartenHighWaterMark>();

        // Read from the container's configuration at first use, for the reason AddJobQueue gives, and
        // asked for in UseBarakoCMS so an out-of-range setting stops startup.
        services.AddSingleton(sp =>
        {
            var options = barakoCMS.Infrastructure.Filters.IdempotencyOptions.FromConfiguration(
                sp.GetRequiredService<IConfiguration>());
            options.Validate();
            return options;
        });
        services.AddSingleton<barakoCMS.Infrastructure.Filters.IdempotencyProtector>();
        services.AddSingleton<FastEndpoints.IGlobalPreProcessor, barakoCMS.Infrastructure.Filters.IdempotencyFilter>();
        // The finalizer completes an idempotency claim on success or releases it on failure, so a
        // failed request stays retryable. See IdempotencyFilter.
        services.AddSingleton<FastEndpoints.IGlobalPostProcessor, barakoCMS.Infrastructure.Filters.IdempotencyFinalizer>();
        // Sensitivity is applied explicitly by the read endpoints (Get/List/History) via
        // ISensitivityService, not as a post-processor: a post-processor's edits did not reach the
        // serialized response, so field-level masking was silently dropped.
    }

    private static void AddBackgroundServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddHostedService<TokenCleanupService>();

        // Background service that applies scheduled publish/unpublish across all tenants
        services.AddHostedService<barakoCMS.Infrastructure.Services.ScheduledContentService>();
        services.AddHostedService<barakoCMS.Infrastructure.Rollups.RollupSweepService>();

        // Background service that refills collections from their outside sources across all tenants.
        // On unless a deployment says otherwise: a staging copy of a production database would
        // otherwise call every one of production's providers on production's interval.
        // Read here, not at the first run request, so a value that is not a number stops the
        // deployment starting instead of failing every run.
        services.AddSingleton(barakoCMS.Infrastructure.Sync.CollectionSyncRunOptions.FromConfiguration(configuration));

        if (barakoCMS.Infrastructure.Sync.CollectionSyncService.IsEnabled(configuration))
        {
            services.AddHostedService<barakoCMS.Infrastructure.Sync.CollectionSyncService>();
        }
    }

    private static void AddForwardedHeaders(IServiceCollection services, IConfiguration configuration)
    {
        // Forwarded headers. Off unless configured, because reading X-Forwarded-For from an
        // untrusted peer would let a caller choose the IP the rate limiter partitions on.
        if (barakoCMS.Infrastructure.Security.ForwardedHeadersSetup.IsEnabled(configuration))
        {
            // Run the same parse once here so a bad proxy list stops the host at startup rather
            // than on the first request that happens to resolve the options.
            barakoCMS.Infrastructure.Security.ForwardedHeadersSetup.Configure(
                new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions(), configuration);
        }

        // Registered either way and decided when the options resolve. UseBarakoCMS asks the host's
        // final configuration, which can switch this on after registration (a host built with
        // extra settings); the middleware then needs the proxy list, not the loopback default.
        services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
        {
            if (barakoCMS.Infrastructure.Security.ForwardedHeadersSetup.IsEnabled(configuration))
            {
                barakoCMS.Infrastructure.Security.ForwardedHeadersSetup.Configure(options, configuration);
            }
        });
    }

    private static void AddRateLimiting(IServiceCollection services, IConfiguration configuration)
    {
        // Rate limiting. Read and validated here so a bad value stops the host before anything else
        // starts. The renderer key is never logged; see RateLimitSetup.
        var rateLimits = barakoCMS.Infrastructure.Security.RateLimitSetup.Read(configuration);
        foreach (var warning in barakoCMS.Infrastructure.Security.RateLimitSetup.Warnings(rateLimits))
        {
            Log.Warning("{RateLimitWarning}", warning);
        }

        // The tile fetch caps are read here for the same reason, and again when the middleware is built.
        _ = barakoCMS.Infrastructure.Security.TileHostCaps.Read(configuration);

        // The limiter itself is built from the container's IConfiguration when UseRateLimiter
        // resolves it, for the reason given on the job queue above: under WebApplicationFactory a
        // test host's settings arrive after this method has run. In production both reads see the
        // same values.
        services.AddRateLimiter(_ => { });
        services.AddSingleton(sp => new barakoCMS.Infrastructure.Security.LookupReferenceThrottle(
            barakoCMS.Infrastructure.Security.RateLimitSetup.Read(sp.GetRequiredService<IConfiguration>()).LookupReference));
        services.AddOptions<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>()
            .Configure<IConfiguration>((options, current) =>
                barakoCMS.Infrastructure.Security.RateLimitSetup.Configure(
                    options, barakoCMS.Infrastructure.Security.RateLimitSetup.Read(current)));
    }

    private static void AddHealthChecksDashboard(IConfiguration configuration)
    {
        barakoCMS.Infrastructure.Health.HealthChecksUiRemoval.WarnIfEnabled(
            configuration, message => Log.Warning("{HealthChecksUiRemoved}", message));
    }

    private static readonly Dictionary<string, string> SslModeMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["disable"] = "Disable",
        ["allow"] = "Allow",
        ["prefer"] = "Prefer",
        ["require"] = "Require",
        ["verify-ca"] = "VerifyCA",
        ["verifyca"] = "VerifyCA",
        ["verify-full"] = "VerifyFull",
        ["verifyfull"] = "VerifyFull"
    };

    /// <summary>The ports the quickstart and <c>dotnet run</c> serve a frontend on.</summary>
    private static readonly string[] DevelopmentOrigins =
        ["http://localhost:3000", "http://localhost:3001", "https://localhost:7049"];

    /// <summary>The origins SecurePolicy allows, empty when nothing may call this API cross-origin.</summary>
    /// <remarks>
    /// The localhost fallback used to apply in every environment, so a deployment that forgot
    /// CORS:AllowedOrigins accepted credentialed requests from a page on one of three localhost
    /// ports, and this API puts the refresh token in a cookie. Outside Development, no configured
    /// origins now means no cross-origin access: a deployment with no browser client needs none,
    /// and one that has a client sees a CORS error naming the setting rather than a hole nobody
    /// looks for.
    /// </remarks>
    internal static string[] ResolveCorsOrigins(string? configured, bool isDevelopment)
    {
        var configuredOrigins =
            configured?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        if (configuredOrigins.Length > 0)
        {
            return configuredOrigins;
        }

        return isDevelopment ? DevelopmentOrigins : [];
    }

    /// <summary>Whether an environment name means Development.</summary>
    /// <remarks>
    /// Separated from the variable it usually reads so the mapping itself can be asserted. The
    /// decision it feeds is which environments get a dummy connection string and which get
    /// parameter values in exception messages, and neither was covered by a test that named an
    /// environment: the callers took a bool and nothing checked what produced it.
    /// </remarks>
    internal static bool IsDevelopment(string? environmentName) =>
        string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves the connection string, taking the Development decision as an argument.
    /// </summary>
    /// <remarks>
    /// The flag is a parameter so a unit test can assert both halves without a host. Callers get it
    /// from <see cref="barakoCMS.Infrastructure.Security.DevelopmentHost"/>.
    /// </remarks>
    internal static string ResolveConnectionString(IConfiguration configuration, bool isDevelopment)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection");
        var dbUrl = configuration["DATABASE_URL"];

        if (!string.IsNullOrWhiteSpace(dbUrl))
        {
            try
            {
                var uri = new Uri(dbUrl);
                var colonIndex = uri.UserInfo.IndexOf(':');
                var rawUsername = colonIndex >= 0 ? uri.UserInfo[..colonIndex] : uri.UserInfo;
                var rawPassword = colonIndex >= 0 ? uri.UserInfo[(colonIndex + 1)..] : "";
                var username = Uri.UnescapeDataString(rawUsername);
                var password = Uri.UnescapeDataString(rawPassword);
                var database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
                var port = uri.Port > 0 ? uri.Port : 5432;

                var sslMode = "Require";
                if (!string.IsNullOrWhiteSpace(uri.Query))
                {
                    var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var param in query)
                    {
                        var parts = param.Split('=', 2);
                        if (string.Equals(parts[0], "sslmode", StringComparison.OrdinalIgnoreCase))
                        {
                            var rawMode = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
                            if (!SslModeMap.TryGetValue(rawMode, out var mappedMode))
                            {
                                throw new ArgumentException($"Invalid sslmode '{rawMode}' in DATABASE_URL.");
                            }
                            sslMode = mappedMode;
                            break;
                        }
                    }
                }

                // Built rather than interpolated. Decoding the credentials above is correct and it
                // makes a case reachable that was not before: a semicolon is legal in a Postgres
                // password, percent-encoding it in the URL is how you are supposed to express one,
                // and UnescapeDataString turns %3B back into a literal ';'. Interpolated, that ends
                // the Password key and the rest of the password is read as another setting, so the
                // deployment fails to connect with a message about an unknown keyword rather than a
                // bad password. The builder escapes it.
                var builder = new Npgsql.NpgsqlConnectionStringBuilder
                {
                    Host = uri.Host,
                    Port = port,
                    Database = database,
                    Username = username,
                    Password = password,
                    SslMode = Enum.Parse<Npgsql.SslMode>(sslMode, ignoreCase: true),
                    // Npgsql puts parameter values into exception messages with this on, and those
                    // messages reach Serilog and whatever ships logs onward. DATABASE_URL is the
                    // convention managed providers use, so this path is the production one: on
                    // there, a failed insert copies the row's personal data into a store with a
                    // different retention policy and a different access list. See #449.
                    IncludeErrorDetail = isDevelopment,
                };

                connectionString = builder.ConnectionString;
            }
            catch (UriFormatException)
            {
                connectionString = dbUrl;
            }
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            // A dummy string turns "nobody configured a database" into a connection refused against
            // localhost, which surfaces long after startup as an unrelated failure. Name the missing
            // setting instead. It stays a dummy in Development, where design-time tooling and the
            // codegen pass need Marten to build a store without a database behind it.
            if (!isDevelopment)
            {
                throw new InvalidOperationException(
                    "No database connection string. Set ConnectionStrings:DefaultConnection or the DATABASE_URL environment variable.");
            }

            return "Server=127.0.0.1;Port=5432;Database=dummy;User Id=postgres;Password=nomartencrash;";
        }

        return connectionString;
    }

    public static IApplicationBuilder UseBarakoCMS(this IApplicationBuilder app)
    {
        // Built here so a module that declares a bad topic stops the host at startup, not on the
        // first feed request.
        app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Realtime.TopicRegistry>();
        app.ApplicationServices.GetRequiredService<barakoCMS.Features.Workflows.WorkflowTriggerRegistry>();
        var configuration = app.ApplicationServices.GetRequiredService<IConfiguration>();
        var env = barakoCMS.Infrastructure.Security.DevelopmentHost.NameFor(app.ApplicationServices);

        // Building the store is what runs each module's ConfigureSchema, and it is built on first
        // use. Asked for here so the schema hook runs before any ConfigureApp below, which is the
        // order MODULES.md states, and so a module whose schema is refused fails as itself and not
        // inside whichever module's ConfigureApp first asked for the store.
        _ = app.ApplicationServices.GetRequiredService<IDocumentStore>();

        // The store knows every event type a module registered. A topic naming one it does not
        // know would never match, so refuse it now.
        app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Realtime.TopicRegistry>()
            .EnsureRegistered(((Marten.Events.EventGraph)app.ApplicationServices
                .GetRequiredService<IDocumentStore>().Options.Events).AllKnownEventTypes().Select(e => e.EventType));

        _ = app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Filters.IdempotencyOptions>();

        UseExceptionHandling(app);

        UseForwardedHeadersAndHttps(app, configuration, env);

        UseSecurityHeaders(app, configuration, env);

        UseApiContractHeader(app);

        UseMetricsScrapeGuard(app, configuration);

        barakoCMS.Infrastructure.Multitenancy.MetricTenantLabel.Configure(configuration);

        app.UseRateLimiter();

        UseObservability(app);

        UseTenantAndAuthentication(app);

        UseRequestMetrics(app);

        app.UseMiddleware<barakoCMS.Infrastructure.Security.RateLimitAfterAuthentication>();

        // Registration is counted here, not in the limiter above, because the limit is the tenant's own.
        app.UseMiddleware<barakoCMS.Infrastructure.Security.SubmissionRateLimit>();

        ModuleAppPipeline.Use(app, app.ApplicationServices.GetServices<IBarakoModule>());

        UseOutputCaching(app);

        UseFastEndpointsPipeline(app);

        // The host is a WebApplication in every supported setup, which is also the route builder.
        if (app is Microsoft.AspNetCore.Routing.IEndpointRouteBuilder routes)
            routes.MapHub<barakoCMS.Infrastructure.Realtime.RealtimeHub>(
                barakoCMS.Infrastructure.Realtime.RealtimeHub.Path,
                o => o.CloseOnAuthenticationExpiration = true);

        UseJobWorkers(app);

        UseHealthEndpoints(app);

        UseOpenApi(app, configuration, env);

        barakoCMS.Infrastructure.Security.RateLimitSetup.RequireRegisteredPolicies(app);

        return app;
    }

    // After TenantResolutionMiddleware so the tenant label sees the resolved tenant, and ahead of
    // the health probes and FastEndpoints, which end the pipeline for the requests they answer.
    // Placed after UseBarakoCMS in Program.cs it only ever saw requests nothing answered.
    // Tenant slug when it is a registered tenant, else the default tenant; "all" when Metrics:TenantLabel is off.
    private static void UseRequestMetrics(IApplicationBuilder app)
    {
        var host = app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Observability.HostMetrics>();
        app.UseHttpMetrics(options =>
        {
            options.SetMetricFactory(host.Factory);
            options.AddCustomLabel(
                barakoCMS.Infrastructure.Multitenancy.MetricTenantLabel.Name,
                context => barakoCMS.Infrastructure.Multitenancy.MetricTenantLabel.ForRequest(context));
        });
    }

    private static void UseExceptionHandling(IApplicationBuilder app)
    {
        // Global exception handler, first so it wraps every downstream middleware and endpoint. The
        // exception and its message are logged; the 500 body carries a fixed reason, because a
        // message can name a table, a setting or a value from the request and the caller may be
        // anonymous.
        app.UseDefaultExceptionHandler(useGenericReason: true);
        app.UseMiddleware<barakoCMS.Infrastructure.Http.MalformedRequestMiddleware>();

        // Inside the handler above, so it is reached first. A missing base URL is a deployment that
        // cannot serve this yet rather than a fault, so it answers 503, and its message names
        // configuration keys, which is for the operator rather than an anonymous caller (#654).
        var notConfiguredLog = app.ApplicationServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("barakoCMS.Infrastructure.Security.CanonicalHost");
        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (barakoCMS.Infrastructure.Security.BaseUrlNotConfiguredException ex) when (!context.Response.HasStarted)
            {
                // The path is caller input and stays out of the log; the message names the setting,
                // which is all the operator needs.
                notConfiguredLog.LogWarning("A link could not be built: {Reason}", ex.Message);
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(barakoCMS.Infrastructure.Security.CanonicalHost.NotConfiguredResponse);
            }
            catch (barakoCMS.Core.Interfaces.ContentUniquenessException ex) when (!context.Response.HasStarted)
            {
                // The content writer refuses the write wherever it was made from, so every route
                // that writes an entry answers the same 409 without a catch of its own. The message
                // names the rule and the type, which the type's definition holds, and no value.
                context.Response.Clear();
                await new FastEndpoints.ProblemDetails(
                        [new FluentValidation.Results.ValidationFailure(string.Empty, ex.Message)],
                        context.Request.Path,
                        context.TraceIdentifier,
                        StatusCodes.Status409Conflict)
                    .ExecuteAsync(context);
            }
        });
    }

    private static void UseForwardedHeadersAndHttps(IApplicationBuilder app, IConfiguration configuration, string? env)
    {
        // Forwarded headers, before anything that reads the client IP or the scheme. Only added
        // when ForwardedHeaders:Enabled names a trusted proxy; see ForwardedHeadersSetup.
        if (barakoCMS.Infrastructure.Security.ForwardedHeadersSetup.IsEnabled(configuration))
        {
            app.UseForwardedHeaders();
        }

        if (env != "Development")
        {
            app.UseHttpsRedirection();
            app.UseHsts();
        }
    }

    private static void UseSecurityHeaders(IApplicationBuilder app, IConfiguration configuration, string? env)
    {
        var csp = barakoCMS.Infrastructure.Security.SecurityHeaders.ContentSecurityPolicy(env);

        // Written as the response starts rather than before next. The exception handler, the
        // malformed request refusal and the 503 above all sit outside this block and clear the
        // response before writing theirs, which wiped headers set here up front. An OnStarting
        // callback survives that clear. Each header is only added when missing, so an endpoint that
        // sets its own Cache-Control still wins.
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                headers.TryAdd("Permissions-Policy", barakoCMS.Infrastructure.Security.SecurityHeaders.PermissionsPolicy);
                headers.TryAdd("Cross-Origin-Opener-Policy", barakoCMS.Infrastructure.Security.SecurityHeaders.CrossOriginOpenerPolicy);
                headers.TryAdd("Cross-Origin-Resource-Policy", barakoCMS.Infrastructure.Security.SecurityHeaders.CrossOriginResourcePolicy);

                // X-XSS-Protection is deliberately not written. Every current browser ignores it, and
                // the auditor it was there to satisfy is not a threat model. While it was honoured its
                // filter introduced holes of its own: "1; mode=block" gave a cross-origin attacker a
                // way to detect content on the page by watching which loads were blocked. The CSP
                // below is the control that actually applies. See issue #271.

                headers.TryAdd("Content-Security-Policy", csp);

                // A token, a key or the caller's own details: no browser or proxy keeps a copy. Pragma
                // is for HTTP/1.0 caches, which do not read Cache-Control.
                if (barakoCMS.Infrastructure.Security.SecurityHeaders.IsNoStorePath(context.Request.Path))
                {
                    headers.TryAdd("Cache-Control", "no-store");
                    headers.TryAdd("Pragma", "no-cache");
                }

                return Task.CompletedTask;
            });

            // Strict-Transport-Security is NOT written here. UseHsts above owns it, configured by
            // HstsPolicy. This block used to append a second copy of the header on every HTTPS
            // request, in every environment: browsers take the first value and ignore the rest, so
            // the effective policy was the framework default rather than the one written here, and a
            // developer on https://localhost was being pinned too.

            await next();
        });
    }

    private static void UseApiContractHeader(IApplicationBuilder app)
    {
        // The HTTP contract version, on every response including a 401, so a console can read it
        // before it ever signs in and again mid-session after a rolling upgrade moves it. See
        // barakoCMS.Features.Monitoring.Meta.ApiContract and CLAUDE.md section 6. Written on start,
        // for the same reason as the security headers above: an error answered outside this block
        // clears the response first.
        var contractVersion = barakoCMS.Features.Monitoring.Meta.ApiContract.Version.ToString();
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.TryAdd(
                    barakoCMS.Features.Monitoring.Meta.ApiContract.HeaderName, contractVersion);
                context.Response.Headers.TryAdd(
                    barakoCMS.Features.Monitoring.Meta.ApiContract.DeliveryHeaderName,
                    barakoCMS.Features.Monitoring.Meta.ApiContract.DeliveryHeaderValue);
                return Task.CompletedTask;
            });

            await next();
        });
    }

    private static void UseMetricsScrapeGuard(IApplicationBuilder app, IConfiguration configuration)
    {
        // The Prometheus endpoint is mapped by the host (barakoCMS/Program.cs) and publishes route
        // names, per-endpoint traffic and process internals. It is guarded here, before endpoint
        // routing can execute it, rather than at the mapping. A scraper cannot sign in, so the
        // credential is the shared Metrics:ScrapeKey; with none set the endpoint serves nobody.
        var metricsScrapeKey = configuration[barakoCMS.Infrastructure.Security.MetricsScrapeAccess.ConfigurationKey];

        app.Use(async (context, next) =>
        {
            if (!barakoCMS.Infrastructure.Security.MetricsScrapeAccess.IsMetricsPath(context.Request.Path))
            {
                await next();
                return;
            }

            var presented = barakoCMS.Infrastructure.Security.MetricsScrapeAccess.PresentedKey(
                context.Request.Headers[barakoCMS.Infrastructure.Security.MetricsScrapeAccess.HeaderName],
                context.Request.Headers.Authorization);

            switch (barakoCMS.Infrastructure.Security.MetricsScrapeAccess.Authorize(metricsScrapeKey, presented))
            {
                case barakoCMS.Infrastructure.Security.MetricsScrapeDecision.Allowed:
                    await next();
                    return;

                case barakoCMS.Infrastructure.Security.MetricsScrapeDecision.Rejected:
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Bearer";
                    return;

                default:
                    // Nothing is configured, so as far as a caller is concerned there is no endpoint.
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
            }
        });
    }

    private static void UseObservability(IApplicationBuilder app)
    {
        // OBSERVABILITY MIDDLEWARE
        // 1. Correlation ID (Must be early to tag everything)
        app.UseMiddleware<barakoCMS.Infrastructure.Middleware.CorrelationIdMiddleware>();

        // 2. Request Logging (Must be after Correlation ID)
        app.UseMiddleware<barakoCMS.Infrastructure.Middleware.RequestResponseLoggingMiddleware>();
    }

    private static void UseTenantAndAuthentication(IApplicationBuilder app)
    {
        // Once per start. In Multi partitions are skipped without a line per pass, so this is where
        // an operator reads that they are.
        if (app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.TenancyOptions>().IsMulti)
        {
            app.ApplicationServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("barakoCMS.Infrastructure.Multitenancy.TenancyMode")
                .LogInformation(
                    "Tenancy:Mode is Multi. The default partition and any partition with no Tenant document are not served, "
                  + "and the workflow runner, the retention sweeps, the credential encryption pass, the scheduled content sweep "
                  + "and the collection sync sweep do not order them. Rows already stored there are left as they are. "
                  + "docs/multi-tenancy.md has a query that lists them.");
        }

        // Resolve the tenant from the subdomain, early so downstream code can read it.
        app.UseMiddleware<barakoCMS.Infrastructure.Multitenancy.TenantResolutionMiddleware>();

        // Stamp the resolved tenant slug on every log event from here on.
        app.UseMiddleware<barakoCMS.Infrastructure.Middleware.TenantLogEnrichmentMiddleware>();

        // CORS (Must be before Authentication/Authorization)
        app.Use(async (context, next) =>
        {
            barakoCMS.Infrastructure.Security.TenantDomainCorsPolicyProvider.VaryByOrigin(context);
            await next();
        });
        app.UseCors(barakoCMS.Infrastructure.Security.TenantDomainCorsPolicyProvider.PolicyName);

        app.UseAuthentication();

        // A read-only key's writes are refused before any endpoint binds a body (else 415 on forms).
        app.UseMiddleware<barakoCMS.Infrastructure.Auth.ReadOnlyKeyMiddleware>();

        // Token Revocation Check (Must be after Authentication)
        app.UseMiddleware<barakoCMS.Infrastructure.Middleware.TokenValidationMiddleware>();

        // Reject tokens minted for a different tenant than the resolved host.
        app.UseMiddleware<barakoCMS.Infrastructure.Multitenancy.TenantAccessMiddleware>();

        // A tenant whose site Mode is Private serves no delivery route without a link or a viewer.
        app.UseMiddleware<barakoCMS.Infrastructure.Multitenancy.PrivateSiteMiddleware>();

        // The request's branch, from X-Branch-Id, once the caller is known (core item 1).
        app.UseMiddleware<barakoCMS.Infrastructure.Envelope.EventEnvelopeMiddleware>();

        app.UseAuthorization();
    }

    private static void UseOutputCaching(IApplicationBuilder app)
    {
        // Output Cache, after CORS/Authentication/Authorization and before the endpoints that read
        // CacheOutput policies, matching Microsoft's documented order. Placed after
        // TenantResolutionMiddleware (above) so a cache key can vary by tenant; placed after
        // UseAuthorization so an endpoint that also requires auth is not served to a caller who
        // never passed it.
        //
        // The health probes branch around it entirely rather than relying on nobody ever calling
        // .CacheOutput() on them. Today's default policy only caches an endpoint that opts in, so
        // /health/ready is not cached either way, but that is one future AddOutputCache base policy
        // away from changing: the health middleware here is registered the classic way (UseHealthChecks
        // on IApplicationBuilder), not as a routed Endpoint, so it has no metadata of its own to carry
        // a NoCache() override. A kubelet reading a stale ready response either kills a healthy pod or
        // keeps sending traffic to a broken one, so this is excluded by path rather than trusted to
        // stay unconfigured.
        app.UseWhen(
            context => !barakoCMS.Infrastructure.Health.HealthProbePaths.IsHealthPath(context.Request.Path.Value),
            branch => branch.UseOutputCache());
    }

    private static void UseFastEndpointsPipeline(IApplicationBuilder app)
    {
        // Global pre/post processors come from DI, so modules can contribute their own (e.g. the
        // DeviceTrust enforcement pre-processor) simply by registering IGlobalPreProcessor/PostProcessor.
        var globalPreProcessors = app.ApplicationServices.GetServices<FastEndpoints.IGlobalPreProcessor>().ToArray();
        var globalPostProcessors = app.ApplicationServices.GetServices<FastEndpoints.IGlobalPostProcessor>().ToArray();

        // Inside the output cache, so the metrics can tell a response it served from one that ran.
        app.Use((context, next) =>
        {
            context.Items[barakoCMS.Infrastructure.Middleware.RequestResponseLoggingMiddleware.ReachedEndpointsKey] = true;
            return next(context);
        });

        // Lets IdempotencyFilter hash a keyed write's body after FastEndpoints has bound it.
        app.UseMiddleware<barakoCMS.Infrastructure.Filters.IdempotencyRequestBuffering>();

        // Inside the output cache, so a cached delivery read is stored with its ETag, and next to the
        // endpoints, so the body it hashes is the one the endpoint wrote.
        app.UseMiddleware<barakoCMS.Infrastructure.Caching.DeliveryValidatorsMiddleware>();

        app.UseFastEndpoints(c =>
        {
            // AllowDuplicateErrors keeps every failure that shares a field name. Without it a
            // content type with three bad fields reports one of them, so the caller fixes it, posts
            // again and is told about the next one.
            c.Errors.UseProblemDetails(x => x.AllowDuplicateErrors = true);

            // A JsonException from the binder keeps its answer; one from server code gets a fixed sentence.
            c.Binding.JsonExceptionTransformer = barakoCMS.Infrastructure.Http.JsonFaultAnswer.Transform;
            // Deserialize incoming Dictionary<string, object> bodies (a content entry's Data, a
            // permission rule's Conditions) exactly the way they are stored — see ObjectJsonConverter.
            // Without this the two halves disagree: money in a request body would arrive as double
            // while the same value round-trips from Postgres as decimal, and nested values would
            // arrive as raw JsonElement, so a lifecycle hook validating a request could not read the
            // payload it is meant to be guarding.
            c.Serializer.Options.Converters.Add(
                new barakoCMS.Infrastructure.Serialization.ObjectJsonConverter());

            // Enums cross the wire as names, not numbers. An int enum renumbers every client the
            // moment a member is inserted, and the admin had the numbering transcribed into its own
            // source to cope.
            //
            // This is the HTTP serializer only. The Marten one above must NOT get this converter:
            // documents are stored with Status as a number and mt_doc_contents_idx_status indexes
            // ((data ->> 'Status')::integer), so writing names there breaks the index cast and every
            // LINQ query that filters on it. Changing storage is a data migration, not a contract
            // change. Reading still accepts a number, so an existing caller keeps working.
            c.Serializer.Options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());

            // A screen save body's tiles and parameters never fail the binding: a list or form saved before dashboards
            // could carry either member in any shape, and it was skipped. The config reader keeps its own strict options.
            foreach (var converter in barakoCMS.Features.Screens.ScreenBodyListConverter.All)
            {
                c.Serializer.Options.Converters.Add(converter);
            }

            c.Serializer.RequestDeserializer =
                barakoCMS.Infrastructure.Serialization.BodilessRequestDeserializer.Create(c.Serializer.Options);

            c.Endpoints.Configurator = ep =>
            {
                ep.PreProcessors(Order.Before, barakoCMS.Infrastructure.Http.JsonFaultAnswer.BindingFinished.Instance);
                if (globalPreProcessors.Length > 0)
                    ep.PreProcessors(Order.Before, globalPreProcessors);
                if (globalPostProcessors.Length > 0)
                    ep.PostProcessors(Order.After, globalPostProcessors);
            };
        });
    }

    private static void UseJobWorkers(IApplicationBuilder app)
    {
        // Starts one worker per command type. Every instance runs workers; the provider's lease
        // is what stops two of them running the same job.
        //
        // The workers start here, before the host applies the schema, so they wait on JobStorageGate
        // before touching storage (#686). ApplyMartenSchemaAsync opens it; starting the host opens it
        // too, for a host that assembles its own startup without the explicit apply. A db-* command
        // does neither, so its workers never create job storage.
        var jobGate = app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Jobs.JobStorageGate>();
        app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(jobGate.Open);
        var jobOptions = app.ApplicationServices.GetRequiredService<barakoCMS.Infrastructure.Jobs.JobOptions>();
        app.ApplicationServices.UseJobQueues(o =>
        {
            o.StorageProbeDelay = TimeSpan.FromSeconds(jobOptions.StorageProbeSeconds);
            o.ExecutionTimeLimit = TimeSpan.FromSeconds(jobOptions.LeaseSeconds);
        });
    }

    private static void UseHealthEndpoints(IApplicationBuilder app)
    {
        // Health check endpoints, unauthenticated because kubelet cannot present a token. The
        // response body stays minimal on all three so anonymous callers cannot enumerate internal
        // check names, descriptions or timings.
        //
        // Three endpoints, not one. UseHealthChecks maps a path prefix, so the more specific paths
        // have to be registered first or "/health" swallows them.
        //
        //   /health/live   the liveness probe. Process-only. A failure here means restart me.
        //   /health/ready  the readiness probe. Database, disk, and the startup seed. A failure
        //                  here means take me out of rotation and leave me running.
        //   /health/build  which build is answering. Not a check; see below.
        //   /health        the full report, for humans and dashboards.
        //
        // Pointing liveness at the full report is what turned a Postgres restart into a
        // simultaneous restart of every replica. See issue #281.
        static Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions Probe(
            Func<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckRegistration, bool> predicate) =>
            new()
            {
                Predicate = predicate,
                ResponseWriter = async (context, report) =>
                {
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync($"{{\"status\":\"{report.Status}\"}}");
                }
            };

        // Which build is answering, as the commit it was built from. Anonymous, like the probes,
        // and for the same reason: the caller is a deploy pipeline, not a signed-in user.
        //
        // A release used to prove a deploy by asking for a 200 and reading back a version string,
        // and a version string cannot tell two builds apart. Today's 3.20.2 and yesterday's 3.20.2
        // are the same characters. A deploy that pulled nothing and restarted nothing answers that
        // check exactly like a deploy that worked. A commit sha cannot (#157).
        //
        // Stamped in at image build time (BARAKO_BUILD_SHA), not read from assembly metadata:
        // .git is in .dockerignore, so SourceLink has nothing to stamp inside the image. Unset
        // means "unknown", which fails the comparison rather than passing it.
        //
        // Its own path rather than a field on /health, so the probe body stays exactly what every
        // dashboard and kubelet already parses.
        var buildSha = Environment.GetEnvironmentVariable("BARAKO_BUILD_SHA");
        if (string.IsNullOrWhiteSpace(buildSha))
        {
            buildSha = "unknown";
        }

        // Serialized rather than interpolated: the value comes from the environment, and a quote in
        // it would otherwise produce a body that is not JSON.
        var buildBody = System.Text.Json.JsonSerializer.Serialize(new { sha = buildSha });

        app.Map("/health/build", branch => branch.Run(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(buildBody);
        }));

        app.UseHealthChecks("/health/live", Probe(check => check.Tags.Contains("live")));
        app.UseHealthChecks("/health/ready", Probe(check => check.Tags.Contains("ready")));
        app.UseHealthChecks("/health", Probe(_ => true));
    }

    private static void UseOpenApi(IApplicationBuilder app, IConfiguration configuration, string? env)
    {
        if (configuration.GetValue("Swagger:Enabled", env == "Development"))
        {
            // Before UseSwaggerGen, because it rewrites that middleware's response: content types
            // are created at runtime, so /api/public/students can only reach the document here.
            app.UseMiddleware<barakoCMS.Infrastructure.OpenApi.DeliveryDocumentMiddleware>();
            app.UseSwaggerGen();
        }
    }

    /// <summary>
    /// Runs <see cref="IBarakoModule.SeedAsync"/> for every registered module, each in its own scope,
    /// session and transaction. Call after <c>UseBarakoCMS</c> during startup. No-op when no modules
    /// are registered.
    /// </summary>
    /// <remarks>
    /// A session per module, not one shared session, and the difference matters in three ways.
    ///
    /// One module throwing used to lose every module's seed, including the ones that had already
    /// succeeded, because a single <c>SaveChangesAsync</c> committed the lot at the end.
    ///
    /// A module calling <c>SaveChangesAsync</c> itself used to commit every other module's
    /// half-finished work, and nothing in the contract said it must not.
    ///
    /// A module could read and modify every other module's uncommitted seed data, because they
    /// shared one identity map. Harmless between first-party modules; not something to leave in
    /// place before third-party ones exist.
    ///
    /// Failures are isolated so one module cannot stop the others, and then rethrown together, so
    /// a host that does nothing fails loudly rather than starting up quietly half-seeded. A host
    /// that would rather continue catches it, which is what the Suite does.
    ///
    /// Cancellation is never treated as a module failure: it propagates immediately.
    /// </remarks>
    /// <exception cref="AggregateException">One or more modules threw. Every other module still ran.</exception>
    public static Task RunBarakoModuleSeedersAsync(this IHost host, CancellationToken ct = default) =>
        RunBarakoModuleSeedersAsync(host.Services, ct);

    /// <summary>
    /// The same, for a caller that has the services but not the host.
    /// </summary>
    /// <remarks>
    /// A test host is the case: <c>WebApplicationFactory</c> exposes an <see cref="IServiceProvider"/>
    /// and no <see cref="IHost"/>. The alternative was for the test fixture to re-implement the loop,
    /// which is how a fixture drifts from the thing it is standing in for, and the drift this
    /// overload exists to end was exactly that: the fixture registered thirteen modules and seeded
    /// none of them, so their endpoints were present and the capabilities those endpoints ask for
    /// were not.
    /// </remarks>
    /// <exception cref="AggregateException">One or more modules threw. Every other module still ran.</exception>
    public static async Task RunBarakoModuleSeedersAsync(
        this IServiceProvider services, CancellationToken ct = default)
    {
        List<IBarakoModule> modules;
        using (var probe = services.CreateScope())
        {
            modules = probe.ServiceProvider.GetServices<IBarakoModule>().ToList();
        }
        if (modules.Count == 0)
            return;

        var failures = new List<Exception>();

        foreach (var module in modules)
        {
            ct.ThrowIfCancellationRequested();

            // A fresh scope per module: IDocumentSession is scoped, so this is what actually gives
            // each module its own session rather than a shared identity map.
            using var scope = services.CreateScope();
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();

            try
            {
                await module.SeedAsync(new ModuleSeedContext(session, scope.ServiceProvider, module.Name), ct);
                var granted = 0;
                if (module.ContentPermissions is { } contentPermissions)
                {
                    granted = await contentPermissions.GrantAsync(
                        session, ct, message => Log.Warning("Module {Module}: {Message}", module.Name, message));
                }
                await session.SaveChangesAsync(ct);
                // A denial is cached for minutes and a new rule would not be seen until it expires.
                if (granted > 0)
                    scope.ServiceProvider.GetService<barakoCMS.Infrastructure.Services.IPermissionResolver>()
                        ?.InvalidateAllPermissions();
            }
            catch (OperationCanceledException)
            {
                throw; // shutting down is not a module fault
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Module {Module} failed to seed. Other modules were unaffected.", module.Name);
                failures.Add(new InvalidOperationException($"Module '{module.Name}' failed to seed.", ex));
            }
        }

        if (failures.Count > 0)
            throw new AggregateException($"{failures.Count} module seeder(s) failed.", failures);
    }

    /// <summary>
    /// Applies all outstanding Marten schema changes to the database, upfront. Call this at startup
    /// BEFORE any seeder runs. It's the deliberate, ordered replacement for
    /// ApplyAllDatabaseChangesOnStartup: because production runs AutoCreate.CreateOnly, which creates
    /// missing objects but never issues DDL on demand for an existing one, the schema must exist
    /// before the seeders query it, and the seeders run before app.Run(), so a boot-time hosted
    /// service is too late. Idempotent: a no-op when the DB already matches the model.
    /// A change CreateOnly refuses (anything needing an ALTER) throws here, failing the deploy loudly
    /// instead of 500ing live writes. That is the upgrade path's entry point: generate the delta with
    /// <c>db-patch</c>, review it, apply it, then deploy. See docs/upgrading-to-4.0.md.
    /// </summary>
    public static async Task ApplyMartenSchemaAsync(this IHost host)
    {
        var store = host.Services.GetRequiredService<Marten.IDocumentStore>();

        // Before everything else the schema apply does, so a host connecting as a superuser never
        // reaches the lock, the ledger or any DDL. Serving path only: the db commands run as the owner.
        await barakoCMS.Infrastructure.Security.DatabaseRoleGuard.AssertAsync(
            host.Services.GetRequiredService<IConfiguration>(),
            barakoCMS.Infrastructure.Security.DevelopmentHost.Of(host.Services.GetService<IHostEnvironment>()),
            store,
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Database"),
            host.Services.GetRequiredService<barakoCMS.Infrastructure.Security.DatabaseRoleGuardKey>());

        // Before the schema, not after. If database tenancy is on and the connection cannot be
        // subject to it, the right outcome is refusing to start, and doing that before any DDL keeps
        // a misconfigured deployment from leaving policies on tables it will then not boot against.
        await barakoCMS.Infrastructure.Multitenancy.DatabaseTenancy.AssertUsableAsync(
            host.Services.GetRequiredService<IConfiguration>(),
            store,
            host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tenancy"));

        // One host at a time from here on, because two hosts creating the same object at once fail
        // on 42P07 and take the whole DDL batch with them. See SchemaApplyLock and issue #609.
        //
        // The preflight is inside the lock, not before it. It computes the migration by comparing the
        // model against the live database, so run outside, it can describe a database another host is
        // halfway through changing and refuse to start over a difference that no longer exists by the
        // time it looks.
        var applyLockConfiguration = host.Services.GetRequiredService<IConfiguration>();
        await barakoCMS.Infrastructure.Services.SchemaApplyLock.RunAsync(store, async () =>
        {
            // Before the schema exists, so a new database gets its ledger rows first. See
            // MigrationLedger.BaselineIfFreshAsync for why that order survives a crash.
            var pendingMigrations = await host.Services.ReconcileMigrationLedgerAsync(store);

            // Refuses a start the declaration cannot serve, with the command that fixes it, in place
            // of the schema refusal Marten would give a line later. Reads nothing when the setting is off.
            await barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitioning.AssertReadyAsync(
                applyLockConfiguration, store);

            // Before the apply, so a module that wants a change CreateOnly will not make is refused by
            // name here rather than by Marten a line later.
            await host.Services.PreflightModuleSchemaAsync(pendingMigrations: pendingMigrations);

            await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();

            // A lookup by slug and a plain list use their columns only where this database has them.
            await barakoCMS.Infrastructure.Schema.SlugKey.CheckAsync(store, CancellationToken.None);
            await barakoCMS.Infrastructure.Schema.ListColumns.CheckAsync(store, CancellationToken.None);
            await barakoCMS.Infrastructure.Schema.ListTotals.CheckAsync(store, CancellationToken.None);
            await barakoCMS.Infrastructure.Schema.SearchSignatures.CheckAsync(
                store, host.Services.GetService<ILoggerFactory>()?.CreateLogger("Database"), CancellationToken.None);

            // After the table exists, so a fresh database has day partitions before the first write.
            if (barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitioning.IsEnabled(applyLockConfiguration))
            {
                await barakoCMS.Infrastructure.Partitioning.WebhookDeliveryPartitioning.MaintainOrWarnAsync(
                    store, DateTimeOffset.UtcNow,
                    host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Database"), CancellationToken.None);
            }

            // Inside the lock, so two hosts starting together do not both rewrite every account.
            await barakoCMS.Infrastructure.Services.UserIdentityBackfill.RunAsync(store);

            // Writes the Status a tenant document stored with only the old flag lacks.
            await barakoCMS.Infrastructure.Services.TenantStatusBackfill.RunAsync(store);
        }, applyLockConfiguration);

        host.Services.GetService<barakoCMS.Infrastructure.Jobs.JobStorageGate>()?.Open();
    }

    /// <summary>
    /// Works out the migration Marten would apply, attributes every object in it to a module or to
    /// core, logs one line per module, and refuses to continue when a module wants a change the
    /// store's <c>AutoCreate</c> policy will not apply. The result is kept for <c>GET /api/modules</c>.
    /// </summary>
    /// <remarks>
    /// Runs when <c>BarakoCMS:Modules:SchemaPreflight</c> is true, and by default only on a
    /// <c>CreateOnly</c> store, because everywhere else the store is about to apply the same
    /// migration anyway. See <see cref="ModuleSchemaPreflight"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">A module wants a change the store refuses.</exception>
    internal static async Task PreflightModuleSchemaAsync(
        this IServiceProvider services,
        CancellationToken ct = default,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? pendingMigrations = null)
    {
        var store = services.GetRequiredService<Marten.IDocumentStore>();
        var configuration = services.GetRequiredService<IConfiguration>();
        // IDocumentStore.Options is the read-only view and does not carry the policy.
        var autoCreate = store is Marten.DocumentStore concrete
            ? concrete.Options.AutoCreateSchemaObjects
            : store.Storage.Database.AutoCreate;

        if (!ModuleSchemaPreflight.IsEnabled(configuration, autoCreate))
        {
            Log.Information(
                "Module schema preflight is off (store runs AutoCreate.{AutoCreate}; {Key} is unset or false).",
                autoCreate, ModuleSchemaPreflight.EnabledKey);
            return;
        }

        List<IBarakoModule> modules;
        using (var probe = services.CreateScope())
        {
            modules = probe.ServiceProvider.GetServices<IBarakoModule>().ToList();
        }

        var findings = await ModuleSchemaPreflight.ComputeAsync(store, modules, ct);
        services.GetRequiredService<ModuleSchemaReport>().Record(findings);

        foreach (var finding in findings.Values.OrderBy(f => f.Owner, StringComparer.Ordinal))
        {
            Log.Information(
                "Module {Module} schema: {NewCount} new object(s) [{New}], {ChangedCount} change(s) to existing objects [{Changed}].",
                finding.Owner,
                finding.NewObjects.Count, string.Join(", ", finding.NewObjects),
                finding.Changes.Count, string.Join(", ", finding.Changes.Select(c => c.Name)));
        }

        ModuleSchemaPreflight.AssertAllowed(findings, autoCreate, pendingMigrations);
    }

    /// <summary>
    /// The configuration a module is allowed to see: its own <c>Modules:{Name}</c> section.
    /// </summary>
    /// <remarks>
    /// A module used to receive the application root, which carries <c>ConnectionStrings</c>,
    /// <c>JWT</c> and <c>InitialAdmin</c>. Nothing about the module contract needs any of those, so
    /// handing them over was authority granted by accident rather than on purpose.
    ///
    /// This does not make a hostile module impossible. In-process code can read the environment or
    /// the filesystem whatever this returns. It means a module that wants a core secret has to reach
    /// around the API to get it, which is both a signal and something a reviewer can grep for.
    ///
    /// The legacy fallback exists so upgrading does not silently un-configure a module that reads a
    /// root section today. It warns rather than failing, because failing to start is a worse outcome
    /// than running with a deprecation notice, and it names both keys so the fix is obvious.
    /// </remarks>
    internal static IConfiguration ModuleConfiguration(IConfiguration root, IBarakoModule module)
    {
        var scopedKey = $"{ModulesConfigurationSection}:{module.Name}";
        var scoped = root.GetSection(scopedKey);

        var legacyKey = module.LegacyConfigurationSection;
        if (string.IsNullOrWhiteSpace(legacyKey))
            return scoped;

        var legacy = root.GetSection(legacyKey);
        if (!legacy.Exists())
            return scoped;

        if (!scoped.Exists())
        {
            Log.Warning(
                "Module {Module} is reading configuration from the deprecated root section {Legacy}. "
                + "Move those settings under {Scoped}. The root section stops being read in a future "
                + "major version.",
                module.Name, legacyKey, scopedKey);

            return legacy;
        }

        // Both present: a half-finished migration. Picking one whole section would silently discard
        // every key left behind in the other, and the module would run misconfigured with nothing
        // said. Layered instead, so each key resolves and the scoped value wins where both define it.
        Log.Warning(
            "Module {Module} has settings in both {Scoped} and the deprecated {Legacy}. Keys are being "
            + "merged with {Scoped} winning. Finish moving them: the root section stops being read in "
            + "a future major version.",
            module.Name, scopedKey, legacyKey);

        return new ConfigurationBuilder()
            .AddConfiguration(legacy)
            .AddConfiguration(scoped)  // added last, so it wins per key
            .Build();
    }

    /// <summary>Root key under which every module's own settings live.</summary>
    internal const string ModulesConfigurationSection = "Modules";

    /// <summary>The unique index on an account manager's account and user, named as migrations/5.2.0/898-accounts.sql creates it.</summary>
    internal const string AccountManagerUniqueIndex = "mt_doc_account_managers_uidx_account_iduser_id";

    /// <summary>The unique index on a membership's user and tenant, named as the 4.7.0 migration creates it.</summary>
    internal const string MembershipUniqueIndex = "mt_doc_memberships_uidx_user_id_tenant_slug";
}
