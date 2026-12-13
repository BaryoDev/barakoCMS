using barakoCMS.Features.Config.Packages;
using barakoCMS.Features.Config.TestCases;
using barakoCMS.Features.Screens;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Caching.Purge;
using barakoCMS.Infrastructure.Links;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Numbering;
using barakoCMS.Infrastructure.Rollups;
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// What a tenant export does with each of the core's own sources: written as stored, written with a
/// secret field dropped, written as a projection, or left out with the reason. A module declares its
/// own with <c>IModuleSchema.TenantExport</c>.
/// </summary>
/// <remarks>
/// <c>TenantDocumentInventoryTests</c> fails for a source with no line here or in a module, and
/// <c>TenantExportPolicyTests</c> fails for an included type that holds a property named like a
/// secret and does not drop it. A secret is dropped by name and counted in the manifest. An
/// exclusion is counted too, with its reason, so the archive says what it does not hold.
/// </remarks>
internal static class CoreTenantExportPolicies
{
    private const string Core = "core";

    public static void Declare(TenantDocumentCatalog catalog)
    {
        DeclareContent(catalog);
        DeclareAutomation(catalog);
        DeclareAccess(catalog);
        DeclareSettings(catalog);
        DeclareLeftOut(catalog);
        DeclareStores(catalog);
    }

    private static void Include<T>(TenantDocumentCatalog catalog, params string[] dropFields) where T : class =>
        catalog.Export<T>(Core, TenantExportMode.Include, null, dropFields);

    private static void IncludeRedacted<T>(
        TenantDocumentCatalog catalog, Func<System.Text.Json.Nodes.JsonObject, IReadOnlyCollection<string>> redactor, params string[] dropFields)
        where T : class =>
        catalog.ExportRedacted<T>(Core, redactor, dropFields);

    private static void Exclude<T>(TenantDocumentCatalog catalog, string reason) where T : class =>
        catalog.Export<T>(Core, TenantExportMode.Exclude, reason, []);

    private static void DeclareContent(TenantDocumentCatalog catalog)
    {
        Include<Models.Content>(catalog);
        Include<ContentTypeDefinition>(catalog);
        Include<ContentTypeSourcingPolicy>(catalog);
        Include<FieldChange>(catalog);
        Include<LocaleSettings>(catalog);
        Include<UrlRedirect>(catalog);
        Include<ExternalNumberUse>(catalog);
        Include<ModuleSeededType>(catalog);
        Include<BlockBinding>(catalog);
        Include<BlockPreset>(catalog);
        Include<BlockSchema>(catalog);
        Include<ScreenDefinition>(catalog);
        Include<CollectionSync>(catalog);
        Include<QueryDefinition>(catalog);
        IncludeRedacted<RequestDefinition>(catalog, TenantExportRedactors.RequestDefinition);
        Include<TenantPackage>(catalog);
        Include<TenantPackageFile>(catalog);
        Include<ConfigTestCase>(catalog);
    }

    private static void DeclareAutomation(TenantDocumentCatalog catalog)
    {
        // A step's credentials are stored protected, in its parameters, in its branches and in its compensation. Runs and
        // logs keep what a step was called with and captured. None of that is written, protected or not: see TenantExportRedactors.
        IncludeRedacted<WorkflowDefinition>(catalog, TenantExportRedactors.WorkflowDefinition);
        IncludeRedacted<WorkflowRun>(catalog, TenantExportRedactors.WorkflowRun);
        IncludeRedacted<WorkflowExecutionLog>(catalog, TenantExportRedactors.WorkflowExecutionLog);

        // The connector's SecretKeys are names, so the target knows what to enter again. The values are ConnectorSecret rows.
        IncludeRedacted<Connector>(catalog, TenantExportRedactors.Connector);
        Exclude<ConnectorSecret>(catalog, "the protected values of connectors. A secret is never written to an archive, and the connector's SecretKeys name what to enter again");
    }

    private static void DeclareAccess(TenantDocumentCatalog catalog)
    {
        Include<Role>(catalog);
        // Name, description, member and role ids and the parent. Nothing a credential, and the ids are the tenant's own.
        Include<UserGroup>(catalog);
        Include<Tenant>(catalog);
        Include<TenantDomain>(catalog, nameof(TenantDomain.Token));
        Include<ServicePrincipal>(catalog);

        // Name, scopes, content types, expiry and the user it acts as. Never the hash, and import mints no key.
        Include<ApiKey>(catalog, nameof(ApiKey.KeyHash));
        Include<Station>(catalog, nameof(Station.KeyHash));

        catalog.Export<Membership>(Core, TenantExportMode.IncludeProjected,
            "written as members.ndjson: the user id, email, display name, role names, status and profile, never the user row", []);
    }

    private static void DeclareSettings(TenantDocumentCatalog catalog)
    {
        IncludeRedacted<TenantSettings>(catalog, TenantExportRedactors.TenantSettings, nameof(TenantSettings.ProtectedValues));
        Include<EmailSettings>(catalog, nameof(EmailSettings.ProtectedApiKey));
        Include<CdnPurgeSettings>(catalog, nameof(CdnPurgeSettings.ProtectedToken));

        catalog.ExportOnRequest<AuditEvent>(Core,
            "the audit log is written only when the request asks for it. It holds other people's addresses and actions, and its hash chain cannot be replayed on import");
    }

    private static void DeclareLeftOut(TenantDocumentCatalog catalog)
    {
        Exclude<IdempotencyRecord>(catalog, "a replay guard for a request, kept for a day, holding a stored response");
        Exclude<MagicLinkToken>(catalog, "a sign-in link in flight, which is a credential");
        Exclude<PendingRegistration>(catalog, "a registration awaiting confirmation, with a password hash and a confirmation token");
        Exclude<PasskeyChallenge>(catalog, "a sign-in challenge in flight, which is a credential");
        Exclude<PasskeyCredential>(catalog, "a person's passkey, which is bound to the host that registered it");
        Exclude<JasperFx.Events.Daemon.DeadLetterEvent>(catalog, "an event the projection daemon could not apply, with its payload and an error text");
        Exclude<SiteShareLink>(catalog, "a share link is a credential, and the hash of its key cannot be used on another host");
        Exclude<ActionLinkUse>(catalog, "a record that a one time link was used, which is a replay guard");
        Exclude<SignedLinkUse>(catalog, "a record that a signed link was used, which is a replay guard");
        Exclude<WebhookDelivery>(catalog, "a delivery log. The request headers it keeps can carry a credential");
        Exclude<OutboxMessage>(catalog, "a queued outbound message, which can carry a signing secret");
        Exclude<WorkflowFieldApplyMarker>(catalog, "a marker that stops a workflow applying a field change twice");
        Exclude<ScheduleClaim>(catalog, "a lease on a scheduled workflow, held by one node");
        Exclude<JobRecord>(catalog, "queued background work, with the payload of a command");
        Exclude<MissedWorkflowTrigger>(catalog, "a trigger waiting to be replayed by the scheduler");
        Exclude<PendingCdnPurge>(catalog, "a cache purge waiting to be sent");
        Exclude<PendingBuild>(catalog, "a site build hook waiting to fire");
        Exclude<RollupMark>(catalog, "a mark that says a rollup needs recomputing, which the target recomputes itself");
        Exclude<RollupSweepState>(catalog, "the position of a background sweep");
        Exclude<TenantExportJob>(catalog, "the record of an export. It describes the export and holds nothing of the tenant's content");
        Exclude<TenantImportJob>(catalog, "the record of an import. It describes the import and holds nothing of the tenant's content");
    }

    private static void DeclareStores(TenantDocumentCatalog catalog)
    {
        catalog.ExportSource("events", TenantExportMode.Exclude,
            "the event history (content versions). The documents hold the current state, and an import starts the history fresh");
        catalog.ExportSource(NumberCounterTable.Name, TenantExportMode.Include);
        catalog.ExportSource(CoreTenantDocuments.AiVectorTablePrefix + "*", TenantExportMode.Exclude,
            "embeddings computed from the tenant's content, in tables the AI module makes at run time. Indexing again rebuilds them");
        catalog.ExportSource(CoreTenantDocuments.KeptDeliveriesTablePrefix + "*", TenantExportMode.Exclude,
            "a copy of the webhook deliveries kept from before the table was partitioned. The live table is the record, and webhook deliveries are not exported either");
    }
}
