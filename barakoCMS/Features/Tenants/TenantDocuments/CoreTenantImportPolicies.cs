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
using barakoCMS.Models;
using barakoCMS.Modules;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// What an import does with each source the export writes, one line per source. A source the export leaves
/// out has no line, except where an exclusion is named here too so the table reads whole. A module's
/// source is imported as stored unless it has a line here, and a test pins today's list so a new one is
/// a decision.
/// </summary>
/// <remarks>
/// Keyed by the source's name, so a module's document can be named without the core referencing the module.
/// <c>TenantImportPolicyTests</c> fails for a core source the export writes that has no line, and for a
/// line that names no source.
/// </remarks>
internal static class CoreTenantImportPolicies
{
    /// <summary>Why the files of an archive are skipped on a host whose file store cannot import them.</summary>
    internal const string FilesCannotImport = "this host's file store cannot import files";

    /// <summary>Why the members are skipped when the request does not ask for them. Names the option.</summary>
    internal const string MembersNotAsked = "members are imported only when the request sets importMembers";

    /// <summary>The name of the import module's job document, which the core cannot name as a type.</summary>
    internal const string ImportJobSource = "BarakoCMS.Import.ImportJob";

    /// <summary>The name of the Files module's record of a file, which the core cannot name as a type.</summary>
    internal const string StoredFileSource = "BarakoCMS.Files.StoredFile";

    /// <summary>The stored numbers of <c>ImportJobState</c> Completed, Failed and Stopped. A test pins them against the enum.</summary>
    internal static readonly long[] ImportJobFinished = [2, 3, 4];

    /// <summary>The stored numbers of <c>RunStatus</c> Succeeded, Failed, PartiallyFailed and Cancelled. A test pins them against the enum.</summary>
    internal static readonly long[] WorkflowRunFinished = [2, 3, 4, 5];

    /// <summary>The stored numbers of <c>FieldChangeState</c> Completed, Abandoned and CompletedWithSkips, which is every state but Running. A test pins them against the enum.</summary>
    internal static readonly long[] FieldChangeFinished = [1, 2, 3];

    public static IReadOnlyDictionary<string, TenantImportPolicy> Decisions { get; } = Build();

    private static Dictionary<string, TenantImportPolicy> Build()
    {
        var table = new Dictionary<string, TenantImportPolicy>(StringComparer.Ordinal);
        AddContent(table);
        AddAutomation(table);
        AddAccess(table);
        AddSettings(table);
        table[NumberCounterTable.Name] = TenantImportPolicy.Import();
        table[ImportJobSource] = TenantImportPolicy.OnlyWhenFinished(
            "a job that is still running describes work that is not running here", "State", ImportJobFinished);

        // A record of a file is imported only with its bytes, through the file store, so it is a skip until a host says its store imports.
        table[StoredFileSource] = TenantImportPolicy.Skip(FilesCannotImport);
        return table;
    }

    private static void Add<T>(Dictionary<string, TenantImportPolicy> table, TenantImportPolicy? policy = null) where T : class =>
        table[typeof(T).FullName!] = policy ?? TenantImportPolicy.Import();

    private static void AddContent(Dictionary<string, TenantImportPolicy> table)
    {
        Add<Models.Content>(table);
        // A definition is taken as stored, but a token field a file left Public is the default the type validator raises to Hidden,
        // so a token minted into it is never public.
        Add<ContentTypeDefinition>(table, TenantImportPolicy.Import(
            (row, _) => barakoCMS.Core.Validation.TokenFields.ApplyDefaults(((ContentTypeDefinition)row).Fields)));
        Add<ContentTypeSourcingPolicy>(table);
        Add<FieldChange>(table, TenantImportPolicy.OnlyWhenFinished(
            "a running change blocks entry writes to its type and has no queue record here to finish it", nameof(FieldChange.State), FieldChangeFinished));
        Add<LocaleSettings>(table);
        Add<UrlRedirect>(table);
        Add<ExternalNumberUse>(table);
        Add<ModuleSeededType>(table);
        Add<BlockBinding>(table);
        Add<BlockPreset>(table);
        Add<BlockSchema>(table);
        Add<ScreenDefinition>(table);
        Add<CollectionSync>(table, TenantImportPolicy.Import((row, adjust) =>
        {
            var sync = (CollectionSync)row;
            sync.Enabled = adjust.EnableWorkflows && sync.Enabled;
        }));
        Add<QueryDefinition>(table);
        Add<RequestDefinition>(table);
        Add<TenantPackage>(table);
        Add<TenantPackageFile>(table);
        Add<ConfigTestCase>(table);
    }

    private static void AddAutomation(Dictionary<string, TenantImportPolicy> table)
    {
        Add<WorkflowDefinition>(table, TenantImportPolicy.Import((row, adjust) =>
        {
            // Due times count from the import, so the first tick does not run what the source missed.
            var definition = (WorkflowDefinition)row;
            definition.Enabled = adjust.EnableWorkflows && definition.Enabled;
            definition.ScheduleArmedAt = adjust.Now.UtcDateTime;

            // Who saved a definition is who its scheduled runs act as. An import is not a save by a person, so the runs act as nobody.
            definition.LastSavedBy = null;
            definition.LastSavedInTenant = null;

            // And a definition with no saver acts as nobody, which judges no rights. So it is marked, and starts no run until a
            // person saves it (see WorkflowDefinition.Imported).
            definition.Imported = true;
        }));
        // A retry of a finished run builds its steps' identity from RunAsUserId. The archive's user is not kept, and a run with no
        // user reads as nobody, which judges no rights, so the run is marked Imported and the runner and the retry route refuse it.
        Add<WorkflowRun>(table, TenantImportPolicy.OnlyWhenFinished(
            "a run that is still going describes work that is not running here", nameof(WorkflowRun.Status), WorkflowRunFinished) with
        {
            Adjust = (row, _) =>
            {
                var run = (WorkflowRun)row;
                run.Imported = true;
                run.RunAsUserId = null;
                run.RunAsContentTypes = null;
            },
        });
        // The stored redaction of a log (masked parameters, no raw error text, marked redacted) is applied as the log is written, so
        // an imported log never holds what the source captured and the redaction pass has nothing left to rewrite.
        Add<WorkflowExecutionLog>(table, TenantImportPolicy.Import((row, _) => barakoCMS.Infrastructure.Services.WorkflowDebugger.RedactStored((WorkflowExecutionLog)row)));
        Add<Connector>(table);
    }

    private static void AddAccess(Dictionary<string, TenantImportPolicy> table)
    {
        // A role that reaches past its handle, or a group that grants one, is refused: see TenantImportReachRules.
        Add<Role>(table, TenantImportPolicy.Import((row, _) => TenantImportReachRules.CheckRole((Role)row)));
        Add<UserGroup>(table, TenantImportPolicy.Import(
            (_, _) => { },
            (row, adjust, ct) => TenantImportReachRules.CheckGroupAsync((UserGroup)row, TenantImportReachRules.LoaderOf(adjust.Session), ct)));
        Add<Tenant>(table, TenantImportPolicy.Apply("the name and the branding of the tenant row"));
        Add<TenantDomain>(table, TenantImportPolicy.Skip("hostnames belong to DNS and are unique across tenants"));
        Add<ServicePrincipal>(table, TenantImportPolicy.Skip("the secret of a service principal is not in the archive and an import mints none"));
        Add<ApiKey>(table, TenantImportPolicy.Skip("the key hash is not in the archive and an import mints no key"));
        Add<Station>(table, TenantImportPolicy.Skip("the key hash is not in the archive and an import mints no key"));
        Add<Membership>(table, TenantImportPolicy.Skip(MembersNotAsked));
    }

    private static void AddSettings(Dictionary<string, TenantImportPolicy> table)
    {
        // The values go through the rules of PUT /api/tenant-settings: see TenantImportSettingsRules.
        Add<TenantSettings>(table, TenantImportPolicy.Import(
            (row, adjust) => TenantImportSettingsRules.Check((TenantSettings)row, adjust.Catalogue, adjust.Warnings ?? new Dictionary<string, long>())));
        Add<EmailSettings>(table);
        Add<CdnPurgeSettings>(table);
        Add<AuditEvent>(table, TenantImportPolicy.Skip("the hash chain of the audit log cannot be replayed"));
        Add<TenantExportJob>(table, TenantImportPolicy.Skip("the record of an export describes the export and not the tenant"));
        Add<TenantImportJob>(table, TenantImportPolicy.Skip("the record of an import describes the import and not the tenant"));
    }

    /// <summary>
    /// True for a source the core owns: a table that is no document, or a document of the host or of the abstractions
    /// assembly, where the core's own models (content, roles, settings) live. A module's document is in neither.
    /// </summary>
    public static bool IsCore(TenantRowSource source) =>
        source.DocumentType is null
        || source.DocumentType.Assembly == typeof(CoreTenantImportPolicies).Assembly
        || source.DocumentType.Assembly == typeof(Models.Content).Assembly;

    /// <summary>
    /// What this host does with a source, from its own tables and never from the archive. A source the export leaves out
    /// is skipped with the export's reason, whatever else the table says.
    /// </summary>
    public static TenantImportPolicy Decide(TenantRowSource source, TenantExportPolicy? export, bool importMembers = false, bool importFiles = false) =>
        Decide(source, export, Decisions, importMembers, importFiles);

    internal static TenantImportPolicy Decide(
        TenantRowSource source, TenantExportPolicy? export, IReadOnlyDictionary<string, TenantImportPolicy> table, bool importMembers = false,
        bool importFiles = false)
    {
        if (export is null || export.Mode == TenantExportMode.Exclude)
        {
            return TenantImportPolicy.Skip(export?.NotWrittenReason ?? "this host has no export policy for it");
        }

        // The one decision the job's own option changes: the members are written only when the request asked.
        if (importMembers && source.DocumentType == typeof(Membership))
        {
            return TenantImportPolicy.Import();
        }

        // And the files, which a host asks for by whether its file store imports them. Its writer is not the generic one.
        if (importFiles && string.Equals(source.Name, StoredFileSource, StringComparison.Ordinal))
        {
            return TenantImportPolicy.Import();
        }

        if (table.TryGetValue(source.Name, out var decided))
        {
            return decided;
        }

        return IsCore(source)
            ? TenantImportPolicy.Skip("this host has no import decision for it")
            : TenantImportPolicy.Import();
    }

    /// <summary>The core sources the export writes that have no line in <paramref name="table"/>. Empty when every one is decided.</summary>
    internal static IReadOnlyList<string> WithoutDecision(
        TenantDocumentInventory inventory, IReadOnlyDictionary<string, TenantImportPolicy> table) =>
        [.. inventory.Sources
            .Where(s => IsCore(s) && inventory.ExportPolicyOf(s) is { Mode: not TenantExportMode.Exclude } && !table.ContainsKey(s.Name))
            .Select(s => s.Name)];
}
