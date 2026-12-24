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

    /// <summary>The uncounted store an erase handles by removing the tenant's rows of the projection floors table.</summary>
    internal const string ProjectionFloorsStore = "mt_event_projection_floors";

    /// <summary>The uncounted store an erase handles through the file store.</summary>
    internal const string FileBytesStore = "stored file bytes outside Postgres";

    /// <summary>
    /// The start of the names of the tables the AI module makes, one for each embedding dimension, when
    /// the database has the pgvector extension. The module holds the same text, and a test holds them equal.
    /// </summary>
    internal const string AiVectorTablePrefix = "barako_ai_embedding_vectors_";

    /// <summary>
    /// The start of the name of the table <c>db-partition webhook-deliveries</c> keeps from before the
    /// move (<c>mt_doc_webhook_deliveries_pre622</c>), which holds every tenant's deliveries as the
    /// store no longer maps them. A test holds this equal to the name the move uses.
    /// </summary>
    internal const string KeptDeliveriesTablePrefix = "mt_doc_webhook_deliveries_pre";

    /// <param name="jobsOnWolverine">Whether durable work runs on Wolverine, which keeps queued payloads in its own tables.</param>
    public static void Declare(TenantDocumentCatalog catalog, bool jobsOnWolverine)
    {
        DeclareTenantRows(catalog);
        DeclareNotTenantOwned(catalog);
        DeclareNotCounted(catalog, jobsOnWolverine);

        catalog.IncludeEventStore();
        catalog.IncludeTenantColumnTable(NumberCounterTable.Name, "tenant_id");

        // Made by the AI module at run time, so the store does not map them. Core lists them by name so
        // a tenant's count and erase reach vectors derived from its content, whether or not the module is on.
        catalog.IncludeTenantColumnTableSet(AiVectorTablePrefix, "tenant_id");

        // Kept for one release by the webhook delivery move, and not mapped, so an erase would miss it.
        // Absent on a database that was never moved, or once the table is dropped, which is not an error.
        catalog.IncludeTenantColumnTableSet(KeptDeliveriesTablePrefix, "tenant_id");
        CoreTenantExportPolicies.Declare(catalog);
    }

    /// <summary>
    /// Places a tenant's data can sit that the walker cannot count, so an erase reads them as work
    /// still to do and not as "nothing else".
    /// </summary>
    private static void DeclareNotCounted(TenantDocumentCatalog catalog, bool jobsOnWolverine)
    {
        if (jobsOnWolverine)
        {
            catalog.NotCounted(
                "wolverine_incoming_envelopes, wolverine_outgoing_envelopes, wolverine_dead_letters",
                "queued background work with its payload serialized in the body, which can carry a tenant's data. "
                + "The tables have no tenant column, so a tenant's rows cannot be selected in SQL; only the "
                + "message body names the tenant");
        }

        catalog.NotCounted(
            ProjectionFloorsStore,
            "one row per projection and tenant (tenant_id) holding a sequence number and no content. The table "
            + "is missing on a database that has not run migrations/5.6.1, so the walker does not count it");

        catalog.NotCounted(
            FileBytesStore,
            "with the Files module the bytes of a stored file can sit in object storage or on disk, named by "
            + "the stored file document, which is counted. The bytes are not");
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
        catalog.TenantKeyed<PasskeyChallenge>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<PasskeyCredential>(Core, slug => x => x.TenantSlug == slug);
        catalog.TenantKeyed<PendingRegistration>(Core, slug => x => x.TenantSlug == slug);

        // The mail row with no tenant is the host's own default and is nobody's.
        // Each holds one row for a tenant, with an id derived from the slug, so an import takes that row and no other.
        catalog.TenantKeyedWithDerivedId<EmailSettings>(Core, slug => x => x.TenantSlug == slug, slug => EmailSettings.IdForTenant(slug));
        catalog.TenantKeyedWithDerivedId<TenantSettings>(Core, slug => x => x.TenantSlug == slug, slug => TenantSettings.IdForTenant(slug));
        catalog.TenantKeyedWithDerivedId<CdnPurgeSettings>(Core, slug => x => x.TenantSlug == slug, slug => CdnPurgeSettings.IdForTenant(slug));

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
            var tenantId = TenantScopes.TenantIdFor(slug);
            if (slug != Models.Tenant.DefaultSlug)
            {
                return x => x.TenantId == tenantId;
            }

            // The default tenant is two partitions, as TenantRowSource.PartitionsOf reads them.
            return x => x.TenantId == tenantId || x.TenantId == Models.Tenant.DefaultSlug;
        });
    }

    private static void DeclareNotTenantOwned(TenantDocumentCatalog catalog)
    {
        catalog.NotTenantOwned<User>(Core, "one row per person across every tenant; a tenant's hold on a person is its Membership row");
        catalog.NotTenantOwned<RefreshToken>(Core, "a sign-in session of a user, not of a tenant");
        catalog.NotTenantOwned<RevokedToken>(Core, "a revoked token id, which is revoked everywhere");
        catalog.NotTenantOwned<OtpCode>(Core, "a code sent to an email address, kept for ten minutes. It names the tenant it was issued in, only to refuse it elsewhere, and expires on its own");
        catalog.NotTenantOwned<MfaSecret>(Core, "a second factor belongs to the person, like the user row");
        catalog.NotTenantOwned<SystemSetting>(Core, "a deployment setting, one set for the whole host");
        catalog.NotTenantOwned<InboundWebhookEvent>(Core, "a webhook carries no tenant, the receiver stores it before it knows whose it is");
        catalog.NotTenantOwned<TenantAccount>(Core, "an account sits above its tenants and outlives any one of them");
        catalog.NotTenantOwned<TenantAccountManager>(Core, "a person's hold on an account, which spans the account's tenants");
        catalog.NotTenantOwned<AccountContentType>(Core, "shared by the tenants of one account, owned by the account");
        catalog.NotTenantOwned<barakoCMS.Data.SeedMarker>(Core, "records which seed ran on this deployment");
        catalog.NotTenantOwned<ScratchRun>(Core, "the ledger of scratch tenants, which holds the slug of a run and no tenant's data. The row also names the tenant the run was for until the scratch tenant is cleaned. It is read by the janitor, and a scratch tenant is cleaned through it and never erased as a tenant");
    }
}
