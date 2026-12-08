using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Filters;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Models;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// The core's own answer, for each document it stores in a table shared by every tenant, to "whose
/// rows are these". A module answers for its own through <c>IModuleSchema</c>. A document stored per
/// tenant is not listed, because the store already knows it.
/// </summary>
/// <remarks>
/// Kept in one file so a reader sees every global table next to the reason it is or is not a tenant's.
/// <c>TenantDocumentInventoryTests</c> fails when a mapped document is missing from here and from the
/// modules, and when a document named for a tenant is called global without an entry in its allowlist.
/// </remarks>
internal static class CoreTenantDocuments
{
    private const string Core = "core";

    public static void Declare(TenantDocumentCatalog catalog)
    {
        DeclareTenantRows(catalog);
        DeclareNotTenantOwned(catalog);

        catalog.IncludeEventStore();
        catalog.IncludeTenantColumnTable(NumberCounterTable.Name, "tenant_id");
    }

    private static void DeclareTenantRows(TenantDocumentCatalog catalog)
    {
        // The registry row of the tenant itself, keyed by its own slug.
        catalog.TenantKeyed<Tenant>(Core, slug => x => x.Slug == slug);

        catalog.TenantKeyed<ApiKey>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<ServicePrincipal>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<Station>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<Membership>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<Role>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<AuditEvent>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<TenantDomain>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<MagicLinkToken>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<PendingRegistration>(Core, slug => x => x.TenantSlug == slug);

        // The mail row with no tenant is the host's own default and is nobody's.
        catalog.TenantKeyed<EmailSettings>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<TenantSettings>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<CdnPurgeSettings>(Core, slug => x => x.TenantSlug == slug);

        // The key opens with the tenant, then the caller, then the client's own key.
        catalog.TenantKeyed<IdempotencyRecord>(Core, slug =>
        {
            var prefix = IdempotencyKeyScope.TenantPrefix(slug);
            return x => x.Key.StartsWith(prefix);
        });

        // Marten's own record of an event its daemon could not apply, stored with the id of the tenant
        // whose stream it was. It holds the event's payload.
        catalog.TenantKeyed<JasperFx.Events.Daemon.DeadLetterEvent>(Core, slug =>
        {
            var tenantId = TenantRowSource.StorageId(slug);
            return x => x.TenantId == tenantId;
        });
    }

    private static void DeclareNotTenantOwned(TenantDocumentCatalog catalog)
    {
        catalog.NotTenantOwned<User>(Core, "one row per person across every tenant; a tenant's hold on a person is its Membership row");
        catalog.NotTenantOwned<RefreshToken>(Core, "a sign-in session of a user, not of a tenant");
        catalog.NotTenantOwned<RevokedToken>(Core, "a revoked token id, which is revoked everywhere");
        catalog.NotTenantOwned<OtpCode>(Core, "a code sent to an email address, before any tenant is chosen");
        catalog.NotTenantOwned<MfaSecret>(Core, "a second factor belongs to the person, like the user row");
        catalog.NotTenantOwned<SystemSetting>(Core, "a deployment setting, one set for the whole host");
        catalog.NotTenantOwned<InboundWebhookEvent>(Core, "a webhook carries no tenant, the receiver stores it before it knows whose it is");
        catalog.NotTenantOwned<TenantAccount>(Core, "an account sits above its tenants and outlives any one of them");
        catalog.NotTenantOwned<TenantAccountManager>(Core, "a person's hold on an account, which spans the account's tenants");
        catalog.NotTenantOwned<AccountContentType>(Core, "shared by the tenants of one account, owned by the account");
        catalog.NotTenantOwned<barakoCMS.Data.SeedMarker>(Core, "records which seed ran on this deployment");
    }
}
