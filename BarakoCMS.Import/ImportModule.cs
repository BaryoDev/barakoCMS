using barakoCMS.Modules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Import;

/// <summary>
/// Optional bulk-import module for barakoCMS. Enable it with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new ImportModule()));</code>
/// It contributes endpoints that analyze an uploaded .xlsx/CSV into a preview grid, import a sheet
/// from the file or from the id analyze returned, and bulk-create content from mapped records.
/// Its one document type is the sheet analyze keeps for 24 hours, and parsing is delegated to the
/// zero-dependency Talaan library.
/// </summary>
public sealed class ImportModule : IBarakoModule
{
    public string Name => "Import";

    public string? PackageId => "BarakoCMS.Import";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    public int HttpContractVersion => 2;

    public string? Category => ModuleCategory.Content;

    public string? Description => "Bulk-create content from xlsx or CSV";

    public string? Glyph => "upload";

    // Endpoints live in this assembly and are discovered via IBarakoModule.EndpointAssemblies
    // (defaulting to this assembly).

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration) =>
        services.AddHostedService<StoredSheetSweepService>();

    /// <summary>
    /// The kept sheet and the background import job, both per tenant. A database that existed before
    /// this release needs migrations/6.0.0/import-stored-sheets.sql and import-jobs.sql, so db-assert
    /// passes before the deploy.
    /// </summary>
    public void ConfigureSchema(IModuleSchema schema)
    {
        schema.For<ImportJob>()
            .DocumentAlias("import_jobs")
            .MultiTenanted();

        schema.For<StoredSheet>()
            .DocumentAlias("import_stored_sheets")
            .MultiTenanted()
            // The expiry and the size are columns of their own as well as parts of the document. The
            // sweep and a tenant's count read what is past its time or not, and the size budgets add
            // sizes up on every keep, and neither of those can touch the data column: it holds the
            // file, so a filter or a sum over it would read every kept sheet.
            .Duplicate(x => x.ExpiresAt, configure: PerTenantColumnIndex("mt_doc_import_stored_sheets_idx_expires_at_tenant"))
            .Duplicate(x => x.SizeBytes, pgType: "bigint", configure: PerTenantColumnIndex("mt_doc_import_stored_sheets_idx_size_bytes_tenant"))
            // The owner's own sheets, newest first, which is what the per owner limit evicts from.
            .Index(x => new { x.OwnerUserId, x.CreatedAt }, PerTenantIndex("mt_doc_import_stored_sheets_idx_owner_created_at_tenant"));

        schema.TenantExport<ImportJob>(TenantExportMode.Include);
        schema.TenantExport<StoredSheet>(TenantExportMode.Exclude,
            "an uploaded sheet kept for a day so an import can read it. It expires on its own and is the person's file, not the tenant's content");
    }

    private static Action<Marten.Schema.DocumentIndex> PerTenantColumnIndex(string name) => idx =>
    {
        idx.Name = name;
        idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
    };

    private static Action<Marten.Schema.ComputedIndex> PerTenantIndex(string name) => idx =>
    {
        idx.Name = name;
        idx.TenancyScope = Marten.Schema.Indexing.Unique.TenancyScope.PerTenant;
    };

    /// <summary>
    /// Gives this module's capability to the roles the import tool was meant for.
    /// </summary>
    /// <remarks>
    /// Core cannot do this: <c>SystemCapabilities.DefaultsFor</c> does not know this module exists.
    /// Additive and idempotent, and it skips a role the host never seeded.
    /// </remarks>
    public Task SeedAsync(IModuleSeedContext context, CancellationToken ct) =>
        ImportCapabilities.Defaults.GrantAsync(context, ct);
}
