using barakoCMS.Modules;

namespace BarakoCMS.FeatureFlags;

/// <summary>
/// Feature flags for barakoCMS. Enable it with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new FeatureFlagsModule()));</code>
///
/// Create a flag, toggle it, and target it by club, user, or percentage. Manage flags at
/// <c>/api/feature-flags/admin</c> (Admin/SuperAdmin); read the evaluated set for the current
/// request at <c>GET /api/feature-flags</c>. Inject <see cref="FeatureFlagService"/> for
/// server-side checks. Flags are global (SingleTenanted) with per-tenant targeting.
/// </summary>
public sealed class FeatureFlagsModule : IBarakoModule
{
    public string Name => "FeatureFlags";

    public string? PackageId => "BarakoCMS.FeatureFlags";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    public int HttpContractVersion => 1;

    public string? Category => ModuleCategory.Platform;

    public string? Description => "Feature flags targeted by tenant, user or percentage";

    public string? Glyph => "flag";

    public string? ConsoleRoutePrefix => FeatureFlagScreens.RoutePrefix;

    public IReadOnlyList<ModuleScreen> ConsoleScreens => FeatureFlagScreens.All;

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<FeatureFlagService>();
        services.AddScoped<ITenantEraseCleanup, FeatureFlagTenantEraseCleanup>();
    }

    public void ConfigureSchema(IModuleSchema schema)
    {
        schema.For<FeatureFlag>()
            .SingleTenanted()
            .DocumentAlias("feature_flags")
            .Index(x => x.Key, i => i.IsUnique = true);

        schema.NotTenantOwned<FeatureFlag>("one definition for the whole deployment; its tenant list says who it applies to, not who owns it (an erase takes the slug out of that list)");
    }

    /// <summary>
    /// Gives this module's capabilities to the roles that already reached its endpoints.
    /// </summary>
    /// <remarks>
    /// Core cannot do this: <c>SystemCapabilities.DefaultsFor</c> does not know this module exists.
    /// Without it the endpoints would be reachable only through the legacy role-name fallback, and
    /// turning that off, which is the point of issue #443, would take the module away from every
    /// Admin. Additive and idempotent, and it skips a role the host never seeded.
    /// </remarks>
    public Task SeedAsync(IModuleSeedContext context, CancellationToken ct) =>
        FeatureFlagCapabilities.Defaults.GrantAsync(context, ct);
}
