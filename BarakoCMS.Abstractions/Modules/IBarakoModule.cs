using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Modules;

/// <summary>
/// An optional, self-contained feature module layered on top of barakoCMS core (e.g. files,
/// pages). A host opts in by registering modules when calling <c>AddBarakoCMS</c>; core stays
/// generic and knows nothing about any particular module.
///
/// A module can contribute DI services, its own strongly-typed Marten documents, FastEndpoints
/// endpoints (in its own assembly), and seed data — implementing only the hooks it needs, since all
/// but <see cref="Name"/> have default no-op implementations.
/// </summary>
public interface IBarakoModule
{
    /// <summary>Stable identifier for logging/diagnostics, e.g. "Files".</summary>
    string Name { get; }

    /// <summary>
    /// Which version of the module contract this module was written against. See
    /// <see cref="ModuleContract"/> for what the contract covers and what moves the number.
    /// </summary>
    /// <remarks>
    /// Declare it:
    /// <code>public int ContractVersion => ModuleContract.Version;</code>
    ///
    /// The default is <c>0</c>, meaning unstated. Core does not refuse a module for stating nothing,
    /// because a module written before 3.21 could not have known to. It reads the assembly instead:
    /// an unstated module whose assembly references <c>BarakoCMS.Abstractions</c> below 6.0.0 was
    /// built against a contract that has since lost members, and the host refuses it at start, by
    /// name, the same way it refuses one that declares version 1. A module built before the contract
    /// package existed is refused only if it overrides a member that was removed. Any other unstated
    /// module loads, and core logs one line at start naming it, so an author can see that the module
    /// says nothing about what it was built against. State the version when you rebuild.
    ///
    /// A module that states a version core cannot support is refused. First-party modules are
    /// compiled against the core they run on, so the number tells a third-party module apart from
    /// the core it was built for.
    /// </remarks>
    int ContractVersion => 0;

    /// <summary>
    /// The version of the HTTP surface this module's own endpoints serve: their routes, the JSON
    /// they accept and return, and the status codes they answer with.
    /// </summary>
    /// <remarks>
    /// Not <see cref="ContractVersion"/>, which says which module contract the module was compiled
    /// against. This one is for whoever calls the module's endpoints over HTTP. Move it when the
    /// module removes or renames a response field, changes a field's type or a status code, or
    /// starts refusing a request it used to accept. It does not move with core's own HTTP versions
    /// or with the module's package version.
    ///
    /// The default is <c>0</c>, meaning unstated: the module serves no endpoints, or its author has
    /// not versioned them. Core reports the number as <c>httpContractVersion</c> in the
    /// <c>modules</c> part of <c>GET /api/meta/describe</c>, which lists enabled modules to callers
    /// who may read <c>GET /api/modules</c>, and does nothing else with it.
    ///
    /// It covers every endpoint the module ships, wherever the route is mounted. A module route
    /// under <c>/api/public/</c> moves this number, not core's delivery number.
    /// </remarks>
    int HttpContractVersion => 0;

    /// <summary>The NuGet package id this module ships as, e.g. "BarakoCMS.Files". Optional.</summary>
    /// <remarks>
    /// Shown by <c>GET /api/modules</c> so a console can print an install line. The default is
    /// null, meaning unstated.
    /// </remarks>
    string? PackageId => null;

    /// <summary>The version of the package this module ships in. Optional.</summary>
    /// <remarks>
    /// Not <see cref="ContractVersion"/> or <see cref="HttpContractVersion"/>. Use
    /// <see cref="ModuleMetadata.VersionOf"/> to read it from the module's assembly. The default
    /// is null, meaning unstated.
    /// </remarks>
    string? PackageVersion => null;

    /// <summary>
    /// Which group a console files this module under. Optional. One of <see cref="ModuleCategory"/>.
    /// </summary>
    /// <remarks>
    /// A closed set, so a console can lay out a page without meeting a name it has no place for.
    /// A value outside the set is reported as null. The default is null, meaning unstated.
    /// </remarks>
    string? Category => null;

    /// <summary>A one-line description for a module list. Optional. The default is null.</summary>
    string? Description => null;

    /// <summary>
    /// The name of an icon in the console's icon set. Optional. The default is null, and a console
    /// shows its own fallback.
    /// </summary>
    string? Glyph => null;

    /// <summary>
    /// Small cards the console draws for this module, each from a route the module serves. Optional.
    /// </summary>
    /// <remarks>
    /// Core lists the cards in <c>GET /api/modules</c> for an enabled module. A card that breaks the
    /// rules on <see cref="ConsoleCard"/> is dropped with a warning, and at most four are kept. The
    /// route answers with <see cref="ConsoleCardContent"/> and must check its own permission, since
    /// the card only names where to look. The default declares nothing.
    /// </remarks>
    IReadOnlyList<ConsoleCard> ConsoleCards => [];

    /// <summary>
    /// Console screens this module asks for, each one of a closed set of kinds. Optional.
    /// </summary>
    /// <remarks>
    /// Core lists the screens in <c>GET /api/modules</c> for an enabled module, and only those whose
    /// <see cref="ModuleScreen.Capability"/> the caller holds (through a global role when the screen
    /// sets <see cref="ModuleScreen.DeploymentWide"/>). A screen that breaks the rules on
    /// <see cref="ModuleScreen"/> is dropped with a warning, and the module's other screens and
    /// cards still show. A signed-in caller reads the screens they may see at
    /// <c>GET /api/modules/screens</c>. A screen can carry <see cref="ModuleScreen.Parameters"/>,
    /// <see cref="ModuleScreen.Links"/> to another screen of the module and
    /// <see cref="ModuleScreenField.Options"/>. A <c>stats</c> screen carries <see cref="ModuleScreen.Stats"/>,
    /// tiles that read numbers from one route of the module. The default declares nothing.
    /// </remarks>
    IReadOnlyList<ModuleScreen> ConsoleScreens => [];

    /// <summary>
    /// The path prefix this module's own routes live under, such as <c>/api/feature-flags</c>. Optional.
    /// </summary>
    /// <remarks>
    /// A screen action or a screen <see cref="ModuleScreen.Route"/> must sit at or under it. Core does
    /// not check that the prefix is yours, and does not list core's own routes to keep it away from
    /// them: a module is installed code, the console calls the route with the caller's own token, and
    /// the route's own permission check decides. Without a prefix a module's screens can name no
    /// action and no route. <c>/api/</c> and one or more segments of letters, digits, hyphens and
    /// underscores, never under <c>/api/auth</c> (the auth route check ignores case). The default is null.
    /// </remarks>
    string? ConsoleRoutePrefix => null;

    /// <summary>
    /// Names of modules that must be configured before this one.
    /// </summary>
    /// <remarks>
    /// Registration order decides who configures services first, and therefore who wins when two
    /// modules touch the same registration. That order is currently whatever the host wrote by
    /// hand, and assembly discovery does not have one to offer.
    ///
    /// Declaring the dependency makes the requirement explicit and enforced: modules are sorted
    /// before anything runs, a missing dependency is refused by name, and a cycle is refused with
    /// the cycle printed. Modules that do not depend on each other keep their declared order, so a
    /// build stays reproducible.
    ///
    /// Only ordering. It does not register the dependency for you, and it does not let you reach
    /// into another module's services.
    /// </remarks>
    IEnumerable<string> DependsOn => Array.Empty<string>();

    /// <summary>
    /// Register the module's services in the container.
    /// </summary>
    /// <param name="configuration">
    /// The module's OWN configuration section, <c>Modules:{Name}</c>, not the application root.
    /// A module receives only its own settings: the root also holds the database connection string,
    /// the JWT signing key and the seeded admin credentials, and no module needs any of them.
    /// Read keys directly (<c>configuration["ApiKey"]</c>) or bind the whole section
    /// (<c>services.Configure&lt;MyOptions&gt;(configuration)</c>).
    /// </param>
    void ConfigureServices(IServiceCollection services, IConfiguration configuration) { }

    /// <summary>
    /// A root-level configuration section this module used to read, for modules that predate the
    /// move to scoped configuration. When <c>Modules:{Name}</c> holds nothing and this section
    /// does, the host passes the legacy section instead and logs a warning naming both.
    ///
    /// Transitional. Without it, upgrading silently un-configures a module: the app starts, the
    /// module registers, and it quietly behaves as though it was never set up. Set it to null once
    /// deployments have moved.
    /// </summary>
    string? LegacyConfigurationSection => null;

    /// <summary>
    /// Which of this module's configuration keys <c>GET /api/modules/{name}/configuration</c> may
    /// show, and to whom. Optional.
    /// </summary>
    /// <remarks>
    /// The default declares nothing, and a module that declares nothing shows nothing: the route
    /// answers with an empty list rather than every key. Declare the keys that are safe to read
    /// (a host, a port, a from address), not the ones that are not. A key holding a credential is
    /// redacted even if listed. See <see cref="ModuleConfigurationView"/>.
    /// </remarks>
    ModuleConfigurationView? ConfigurationView => null;

    /// <summary>
    /// Settings a tenant administrator may override for their own tenant, in named sections. Optional.
    /// </summary>
    /// <remarks>
    /// Each key says what it is (description, category), whether it is a secret, whether a tenant
    /// may override it, and which configuration key holds the host default. The host serves the
    /// declared sections at <c>/api/tenant-settings/{section}</c> and rejects anything not declared.
    /// A module reads the effective value through <c>ITenantSettings</c>. The default declares
    /// nothing. See <see cref="ModuleSettingsSection"/>.
    /// </remarks>
    IReadOnlyList<ModuleSettingsSection> SettingsSections => [];

    /// <summary>
    /// Which seeded roles start with which rights on the content types this module seeds. Optional.
    /// </summary>
    /// <remarks>
    /// Seeding a content type in <see cref="SeedAsync"/> gives no role any right on it, and only
    /// SuperAdmin passes a content check without a rule. Declare the rights here and the host
    /// grants them after <see cref="SeedAsync"/> returns, in the same session. See
    /// <see cref="ContentPermissionDefaults"/> for what is and is not overwritten.
    ///
    /// The default declares nothing, and a module that declares nothing grants nothing, as before.
    /// </remarks>
    ContentPermissionDefaults? ContentPermissions => null;

    /// <summary>
    /// Register the module's own document types and indexes.
    /// </summary>
    /// <remarks>
    /// <paramref name="schema"/> accepts only types from assemblies this module ships. Everything
    /// chains as before; only the entry point changed:
    /// <code>
    /// schema.For&lt;MyDocument&gt;().Index(x =&gt; x.SomeField);
    /// </code>
    /// </remarks>
    void ConfigureSchema(IModuleSchema schema) { }

    /// <summary>
    /// Name the realtime topics this module offers. Optional. Event types listed here must also be
    /// registered with <see cref="IModuleSchema.AddEventType{TEvent}"/>.
    /// </summary>
    void ConfigureTopics(IModuleTopics topics) { }

    /// <summary>
    /// Name the workflow triggers this module fires. Optional. A workflow can only be saved on a
    /// trigger that core or a module registered.
    /// </summary>
    /// <remarks>
    /// Called once, when the host builds its trigger registry at startup. A bad or duplicate name
    /// stops the host with an error naming this module. Fire a registered trigger with
    /// <see cref="barakoCMS.Core.Interfaces.IWorkflowTriggers"/>.
    /// </remarks>
    void ConfigureWorkflowTriggers(IModuleWorkflowTriggers triggers) { }

    /// <summary>
    /// Add the workflow action types this module provides. Optional. Each type starts with this
    /// module's <see cref="Name"/> and a dot, for example <c>Sample.PostItem</c>.
    /// </summary>
    /// <remarks>
    /// Called once, when the host adds modules at startup. A type outside the prefix, one core owns
    /// or one already added stops the host with an error naming this module and the type.
    /// </remarks>
    void ConfigureWorkflowActions(IModuleWorkflowActions actions) { }

    /// <summary>
    /// Add the wait triggers this module provides for the <c>Wait</c> step. Optional. Each kind
    /// starts with this module's <see cref="Name"/> and a dot, for example <c>Shop.OrderPaid</c>.
    /// </summary>
    /// <remarks>
    /// Called once, when the host adds modules at startup. A kind outside the prefix, one core owns
    /// or one already added stops the host with an error naming this module and the kind. The module
    /// resumes the runs parked on it with <see cref="barakoCMS.Core.Interfaces.IWorkflowWaits"/>.
    /// </remarks>
    void ConfigureWorkflowWaits(IModuleWorkflowWaits waits) { }

    /// <summary>
    /// Add kinds of expected outcome and kinds of <c>when</c> event for the test cases of a configuration. Optional.
    /// Each key starts with this module's <see cref="Name"/> and a dot, for example <c>Shop.invoiceSent</c>.
    /// </summary>
    /// <remarks>
    /// Called once, when the host adds modules at startup. A key outside the prefix, one core owns or one already
    /// added stops the host with an error naming this module and the key. A kind runs only in the scratch tenant of
    /// a test run, and is handed no service. See <see cref="IConfigTestExpectation"/> and <see cref="IConfigTestEvent"/>.
    /// </remarks>
    void ConfigureConfigTests(IModuleConfigTests tests) { }

    /// <summary>
    /// Add kinds of data step for solution packages. Optional. Each key starts with this module's
    /// <see cref="Name"/> and a dot, for example <c>Shop.normalizePhone</c>.
    /// </summary>
    /// <remarks>
    /// Called once, when the host adds modules at startup. A key outside the prefix, one core owns or one already
    /// added stops the host with an error naming this module and the key. A kind runs only in the upgrade's own
    /// transaction, and is handed no service. See <see cref="IDataStepKind"/>.
    /// </remarks>
    void ConfigureDataSteps(IModuleDataSteps steps) { }

    /// <summary>
    /// Add data sources for dashboard tiles. Optional. Each name starts with this module's
    /// <see cref="Name"/> and a dot, for example <c>Shop.revenue</c>.
    /// </summary>
    /// <remarks>
    /// Called once, when the host adds modules at startup. A name outside the prefix or one already added
    /// stops the host with an error naming this module and the name. A tile that names a source answers with the
    /// presentation kind it already has, so no console changes. The source runs as the caller of the tile.
    /// </remarks>
    void ConfigureScreenTileSources(IModuleScreenTileSources sources) { }

    /// <summary>
    /// Add middleware to the request pipeline, at the one position core gives modules.
    /// </summary>
    /// <remarks>
    /// Called once, from <c>UseBarakoCMS</c>, for enabled modules only and in the order modules are
    /// configured (<see cref="DependsOn"/> first, then registration order). The first module's
    /// middleware is outermost: it sees a request before the next module's and the response after.
    /// It is called after <see cref="ConfigureSchema"/> and before <see cref="SeedAsync"/>, on
    /// every start of the host, including one that only runs a database command, so keep it to
    /// adding middleware.
    ///
    /// <b>Where it runs.</b> After forwarded headers, the security headers, core's rate limiter,
    /// the correlation id, tenant resolution, CORS, authentication, the token revocation check,
    /// the tenant access check and <c>UseAuthorization</c>. Before core's output cache and before
    /// any endpoint runs. So in your middleware the tenant is resolved, <c>HttpContext.User</c> is
    /// the caller (anonymous on an endpoint that allows it), and a request core refused earlier in
    /// that list never arrives. Capability gates and the other global pre-processors run later,
    /// inside the endpoint, so a request that reaches your middleware can still be answered 403.
    /// The health probes under <c>/health</c> skip module middleware.
    ///
    /// <b>Response headers.</b> Write them in <c>HttpContext.Response.OnStarting</c>. A header
    /// written before <c>next</c> on a route core caches is stored with the cached response and
    /// replayed to later callers.
    ///
    /// <b>What you are handed.</b> <paramref name="app"/> is a branch of the pipeline that belongs
    /// to this module, not the host application. Middleware added to it lands at the position
    /// above and nowhere else, and the branch does not carry the host's route builder: a module's
    /// endpoints ship in <see cref="EndpointAssemblies"/>. <c>app.ApplicationServices</c> is the
    /// host's container.
    ///
    /// Throwing here stops startup with an error naming this module.
    /// </remarks>
    void ConfigureApp(IApplicationBuilder app) { }

    /// <summary>
    /// Assemblies FastEndpoints should scan for this module's endpoints. Defaults to the module's
    /// own assembly, which is correct when the module type ships alongside its endpoints.
    /// </summary>
    IEnumerable<Assembly> EndpointAssemblies => new[] { GetType().Assembly };

    /// <summary>
    /// Assemblies whose document types this module may configure through <see cref="ConfigureSchema"/>.
    /// Defaults to the module's own assembly.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="EndpointAssemblies"/> on purpose. Sharing one list means widening
    /// endpoint scanning also widens what a module may configure, so listing <c>barakoCMS</c> to have
    /// its endpoints scanned would grant permission to re-map core's documents. Two declarations, two
    /// questions: where are my endpoints, and what data do I own.
    ///
    /// Override this only for a module that ships its document types in a separate assembly, which
    /// the endpoint list would not cover because that assembly contains no endpoints.
    /// </remarks>
    IEnumerable<Assembly> SchemaAssemblies => new[] { GetType().Assembly };

    /// <summary>
    /// Seed idempotent baseline data (roles, reference data, content types) through barakoCMS types
    /// only. Runs only when the host invokes <c>RunBarakoModuleSeedersAsync</c>.
    /// </summary>
    /// <remarks>
    /// The context is yours alone and the host commits it. Do not call <c>SaveChangesAsync</c>
    /// yourself: the host does it once your seed returns, and committing early gives up the
    /// all-or-nothing property your own seed relies on.
    ///
    /// You cannot see another module's seed data here, committed or not, and it cannot see yours.
    /// <see cref="DependsOn"/> does order seeding as well as configuration, but the contexts are
    /// isolated, so a module that ran earlier has committed data you still cannot read from here.
    /// Seed only what your own module owns.
    ///
    /// Throwing fails your module's seed and nobody else's. It is logged against your module name
    /// and rethrown to the host once every module has had its turn.
    /// </remarks>
    Task SeedAsync(IModuleSeedContext context, CancellationToken ct) => Task.CompletedTask;
}
