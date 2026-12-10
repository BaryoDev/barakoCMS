using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BarakoCMS.Files;

/// <summary>
/// Optional file-attachment module for barakoCMS. Enable it with:
/// <code>services.AddBarakoCMS(config, m =&gt; m.Add(new FilesModule()));</code>
/// Adds <c>POST /api/files</c> (upload), <c>GET /api/files</c> (list),
/// <c>GET /api/files/{id}</c> (authenticated download), <c>GET /api/files/{id}/meta</c> (metadata),
/// <c>PATCH /api/files/{id}</c> (update alt text and caption), <c>GET /api/files/{id}/usage</c> (usage),
/// and <c>DELETE /api/files/{id}</c> (delete). <c>GET /api/public/files/{id}</c> (download) and
/// <c>GET /api/public/files/{id}/meta</c> (metadata) are anonymous, for public files only. Bytes go through
/// <see cref="IFileStorage"/> — Postgres by default, or an S3-compatible store when the
/// <c>BarakoCMS.Files.S3</c> module is also registered. Both work; the user chooses by whether they
/// add the S3 module and configure it.
/// </summary>
public sealed class FilesModule : IBarakoModule
{
    public string Name => "Files";

    public string? PackageId => "BarakoCMS.Files";

    public string? PackageVersion => ModuleMetadata.VersionOf(GetType());

    public string? Category => ModuleCategory.Content;

    public string? Description => "File uploads stored in Postgres";

    public string? Glyph => "paperclip";

    // 2: a private file somebody else uploaded opens to manage_all_files, not to the role names
    // Admin and SuperAdmin, so a caller that only had the name now gets 404 or 403 (#886).
    // 3: a storage region that ends with a line feed is refused where it used to be accepted.
    public int HttpContractVersion => 3;

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        /* Default storage. The S3 module, when present, replaces this (it runs after and overrides). */
        services.TryAddScoped<IFileStorage, PostgresFileStorage>();

        // Which storage a request writes to and reads from. Postgres is registered on its own too,
        // so a file stored there stays readable after the tenant or the operator moves to a bucket.
        services.TryAddScoped<PostgresFileStorage>();
        services.TryAddSingleton<BarakoCMS.Files.Storage.IStorageEnvironment, BarakoCMS.Files.Storage.NoStorageEnvironment>();
        services.TryAddScoped<BarakoCMS.Files.Storage.FileStorageResolver>();
        services.AddScoped<barakoCMS.Modules.ITenantEraseCleanup, StorageSettingsEraseCleanup>();
        services.AddScoped<barakoCMS.Modules.ITenantExportContributor, FilesExportContributor>();

        // Replaces the core's default, which refuses. Added rather than TryAdded so it wins whether
        // the core registered its default before this module or after.
        services.AddScoped<barakoCMS.Core.Interfaces.IFileStore, FileStore>();

        // Scanning is off unless Files:Scanner:Address names a clamd. That is the default and it is
        // what every existing deployment does, so upgrading changes nothing about what an upload
        // does. Registered as a concrete type either way so the upload path has one object to talk
        // to; which one it gets is the only difference.
        var scanner = configuration[$"{FileScannerOptions.Section}:Address"];

        if (string.IsNullOrWhiteSpace(scanner))
        {
            services.TryAddSingleton<IFileScanner, NoFileScanner>();
        }
        else
        {
            services.TryAddSingleton<IFileScanner, ClamAvScanner>();
        }

        // Resizing is stateless, so one instance. The variant cache is per request because it
        // writes through the request's Marten session and the storage provider bound to it.
        services.TryAddSingleton<IImageResizer, SkiaImageResizer>();
        services.TryAddScoped(sp => new ImageVariants(
            sp.GetRequiredService<IDocumentSession>(),
            sp.GetRequiredService<BarakoCMS.Files.Storage.FileStorageResolver>(),
            sp.GetRequiredService<IImageResizer>(),
            sp.GetRequiredService<IConfiguration>()));
    }

    public void ConfigureSchema(IModuleSchema schema)
    {
        // On an existing database the ParentFileId index is NOT created: production runs
        // AutoCreate.CreateOnly, which creates a missing object and never alters one that is there,
        // and stored_files exists on every deployed instance. Nothing in production queries by it
        // yet (a variant is loaded by its derived id), so this costs nothing today and has to be
        // applied by hand before anything does. See migrations/4.2.0/stored-files-parent-index.sql.
        schema.For<StoredFile>()
            .DocumentAlias("stored_files")
            .Index(x => x.CreatedAt)
            .Index(x => x.UploadedBy)
            .Index(x => x.ParentFileId);

        /* Blob bytes for the Postgres provider, keyed by the storage key (a string id). */
        schema.For<FileBlob>()
            .DocumentAlias("file_blobs");

        // One per tenant: where its new uploads go.
        schema.For<BarakoCMS.Files.Storage.StorageSettings>()
            .DocumentAlias("storage_settings");

        // A tenant export writes the file rows as stored and the bytes through the contributor below.
        schema.TenantExport<StoredFile>(TenantExportMode.Include);
        schema.TenantExport<FileBlob>(TenantExportMode.Exclude,
            "the bytes of a file stored in Postgres. They are written as files/ entries by the files contributor, not as rows");
        schema.TenantExport<BarakoCMS.Files.Storage.StorageSettings>(TenantExportMode.Include, null,
            nameof(BarakoCMS.Files.Storage.StorageSettings.S3));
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
        FileCapabilities.Defaults.GrantAsync(context, ct);
}
