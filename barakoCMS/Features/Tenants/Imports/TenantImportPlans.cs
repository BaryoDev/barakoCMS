using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.Imports.Check;
using barakoCMS.Features.Tenants.TenantDocuments;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>A plan, with the two facts about the file that a job keeps to know it is the same file later.</summary>
/// <param name="Plan">What an import of the archive would do. Every refusal is a fixed sentence.</param>
/// <param name="ManifestSha256">The SHA-256 of the manifest as read, or null when the archive was refused before its manifest was read.</param>
/// <param name="ArchiveBytes">The length of the file when it was read, or 0 when it was empty or could not be read.</param>
/// <param name="Manifest">The manifest as read, for a job that needs its parts. Null when the archive was refused before the manifest was parsed.</param>
internal sealed record TenantImportPlanned(Response Plan, string? ManifestSha256, long ArchiveBytes, TenantImportManifest? Manifest = null)
{
    /// <summary>True when the archive is one this host would write: the plan has no refusal and says it can be imported.</summary>
    public bool Accepted => Plan.Refusals.Count == 0 && Plan.CanImport;
}

/// <summary>
/// Reads an archive in the import folder and builds the plan for a handle. The check route answers it, and a start and
/// every run of an import job build the same plan again, so the three cannot disagree about what an archive holds.
/// </summary>
/// <remarks>
/// The state of the handle is a parameter: the route reads it, a run that already owns the claimed handle passes
/// <see cref="TenantImportHandleState.Free"/>. Nothing here writes. The file is opened with <c>FileShare.Read</c>, and an
/// empty file is never opened, because a named pipe reports no length and opening one waits for a writer.
/// </remarks>
internal static class TenantImportPlans
{
    public static async Task<TenantImportPlanned> PlanAsync(
        string path, string handle, TenantImportHandleState state, TenantExportOptions limits, TenantDocumentWalker walker, CancellationToken ct,
        bool importMembers = false, bool importFiles = false)
    {
        var version = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion();
        TenantImportArchiveRead read;
        long length;
        try
        {
            // An empty file is no zip, and a named pipe reports no length: neither is opened, since opening a pipe waits for a writer.
            if (new FileInfo(path).Length == 0)
            {
                return new(TenantImportPlanner.Unreadable([TenantImportArchive.NotAZip], state, version), null, 0);
            }

            // The read is synchronous and can take seconds for a large archive, so it does not hold the request's thread.
            // The length is taken from the stream that is read, so the length and the manifest hash are of one file.
            (read, length) = await Task.Run(() =>
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
                return (TenantImportArchive.Read(file, limits.PartMaxBytes, ct), file.Length);
            }, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(TenantImportPlanner.Unreadable([TenantImportArchive.Unreadable], state, version), null, 0);
        }

        using (read.Manifest)
        {
            return PlanRead(read, length, handle, state, limits, walker, importMembers, importFiles);
        }
    }

    /// <summary>
    /// The plan of an archive that is already read, for a run that holds the file open and reads its parts from the same
    /// stream. The manifest document is left to the caller.
    /// </summary>
    public static TenantImportPlanned PlanRead(
        TenantImportArchiveRead read, long length, string handle, TenantImportHandleState state, TenantExportOptions limits, TenantDocumentWalker walker,
        bool importMembers = false, bool importFiles = false)
    {
        var version = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion();
        if (!read.Readable)
        {
            return new(TenantImportPlanner.Unreadable(read.Refusals, state, version), null, length);
        }

        var manifest = TenantImportManifest.Parse(read.Manifest!.RootElement);
        var host = new TenantImportHost(handle, version, state, walker.Inventory(), limits.MaxBytes, importMembers, importFiles);
        return new(TenantImportPlanner.Build(manifest, read.Entries, host), read.ManifestSha256, length, manifest);
    }
}
