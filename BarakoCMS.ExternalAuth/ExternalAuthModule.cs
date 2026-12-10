using System.Threading.RateLimiting;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.ExternalAuth;

/// <summary>
/// External / social sign-in for barakoCMS. Enable it with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new ExternalAuthModule()));</code>
///
/// Adds "Continue with Facebook / Google / LinkedIn / GitHub" (<c>GET /api/auth/{provider}/start</c>
/// and <c>/callback</c>). Each provider proves the person's verified email; we match it to a global
/// user (creating one if new) and issue the same tenant-scoped, device-bound token as the built-in
/// flows. Profile details (photo, birthday, location) are captured per provider into a global
/// <see cref="SocialProfile"/> (exposed at <c>GET /api/me/profile</c>). <c>GET /api/auth/providers</c>
/// reports which providers are configured. A provider is active only when its client id/secret are set.
///
/// Any OpenID Connect provider can be added by configuration under <c>Oidc:Providers:{name}</c>
/// (<c>GET /api/auth/oidc/{name}/start</c> and <c>/callback</c>). Those are matched to a user by
/// issuer and subject, kept in <see cref="ExternalIdentity"/>, and by verified email only the first time.
/// A provider that posts its answer back (Apple) gets a POST callback too, and a provider that lists
/// <c>IdTokenAudiences</c> takes <c>POST /api/auth/oidc/{name}/id-token</c> from native apps.
/// </summary>
public sealed class ExternalAuthModule : IBarakoModule
{
    public string Name => "ExternalAuth";

    public string? PackageId => "BarakoCMS.ExternalAuth";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    // 2: a provider name, client secret or nonce that ends with a line feed is refused where it
    // used to be accepted.
    // 3: the device, state and club cookies carry the __Host- prefix and the old names are not read,
    // and the exchange refuses a caller whose X-Tenant is not the club the sign-in started in.
    public int HttpContractVersion => 3;

    public string? Category => ModuleCategory.Access;

    public string? Description => "Social sign-in through OAuth";

    public string? Glyph => "log-in";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // Outbound HTTP for the OAuth token exchange + userinfo lookups.
        services.AddHttpClient();

        // One per process: they hold the discovery and key cache and the spent states.
        services.AddSingleton<OidcBackchannel>();
        services.AddSingleton<OidcClientSecrets>();
        services.AddSingleton<OidcConsumedStates>();
        services.AddSingleton<OidcUsedNonces>();
        services.AddSingleton<OidcGrantSignIn>();
        services.AddHostedService<OidcConfigurationReport>();

        // Start and callback are anonymous and each can cost an outbound call, so they get their own
        // bucket per client address instead of only the global one. Read from the root configuration
        // when a partition is created, like the provider sections themselves.
        services.Configure<RateLimiterOptions>(options =>
            options.AddPolicy(OidcSupport.RateLimitPolicy, context =>
            {
                var limits = context.RequestServices.GetRequiredService<IConfiguration>();
                var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

                return RateLimitPartition.GetFixedWindowLimiter($"oidc-{ip}", _ =>
                    new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = OidcSupport.Positive(limits, "PermitLimit", OidcSupport.DefaultPermitLimit),
                        Window = TimeSpan.FromSeconds(
                            OidcSupport.Positive(limits, "WindowSeconds", OidcSupport.DefaultWindowSeconds)),
                    });
            }));

        // The exchange and the deletion routes are anonymous too, and one of them can end an
        // account, so they share a tighter bucket of their own.
        services.AddOptions<RateLimiterOptions>().Configure<IConfiguration>(SocialRateLimit.Register);

        services.AddScoped<UserEraser>();
        services.AddHostedService<FacebookDeletionSweeper>();
    }

    public void ConfigureSchema(IModuleSchema schema)
    {
        // Profile details belong to the global user identity, not a single tenant.
        schema.For<SocialProfile>()
            .SingleTenanted()
            .DocumentAlias("social_profiles")
            .Index(x => x.UserId, i => i.IsUnique = true);

        // Global for the same reason. The id is derived from issuer and subject, so one provider
        // account has one row, and linking it again replaces that row.
        schema.For<ExternalIdentity>()
            .SingleTenanted()
            .DocumentAlias("external_identities");

        // Global too, keyed by tenant slug: one claim-to-role map per tenant.
        schema.For<ExternalRoleMap>()
            .SingleTenanted()
            .DocumentAlias("external_role_maps");

        // Global too, keyed by tenant slug: the providers a tenant allows.
        schema.For<ExternalProviderSettings>()
            .SingleTenanted()
            .DocumentAlias("external_provider_settings");

        // Global too: a nonce is spent for the issuer, whichever club the sign-in was for.
        schema.For<OidcUsedNonce>()
            .SingleTenanted()
            .DocumentAlias("oidc_used_nonces")
            .Index(x => x.ExpiresAt);

        // Global too: a handoff code is collected by the browser that started the sign-in, whichever
        // club it was for. Optimistic concurrency is what lets exactly one of two exchanges win.
        schema.For<SocialHandoffCode>()
            .SingleTenanted()
            .DocumentAlias("social_handoff_codes")
            .UseOptimisticConcurrency(true)
            .Index(x => x.ExpiresAt);

        // Global too: Facebook's deletion callback has no club.
        schema.For<FacebookDeletionRequest>()
            .SingleTenanted()
            .DocumentAlias("facebook_deletion_requests")
            .UseOptimisticConcurrency(true)
            .Index(x => x.ExpiresAt)
            .Index(x => x.SettledAt);

        DeclareTenantOwnership(schema);
    }

    /// <summary>Says which of the single tenanted documents above hold a tenant's rows, so a tenant can be counted and erased whole.</summary>
    private static void DeclareTenantOwnership(IModuleSchema schema)
    {
        // The id is the tenant slug, lowercased.
        schema.TenantKeyed<ExternalRoleMap>(slug => x => x.Id == slug);
        schema.TenantKeyed<ExternalProviderSettings>(slug => x => x.Id == slug);
        schema.TenantExport<ExternalRoleMap>(TenantExportMode.Include);
        schema.TenantExport<ExternalProviderSettings>(TenantExportMode.Include);

        schema.NotTenantOwned<SocialProfile>("a person's profile, kept once across tenants like the user row");
        schema.NotTenantOwned<ExternalIdentity>("links a provider account to a user, whichever tenant the sign-in was for");
        schema.NotTenantOwned<OidcUsedNonce>("a spent nonce, kept until it expires so a token cannot be replayed");
        schema.NotTenantOwned<SocialHandoffCode>("a sign-in code that lives for seconds");
        schema.NotTenantOwned<FacebookDeletionRequest>("a deletion request for a person, which arrives with no tenant");
    }
}
