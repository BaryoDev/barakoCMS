using barakoCMS.Core.Interfaces;
using barakoCMS.Modules;
using Marten;

namespace BarakoCMS.Files;

/// <summary>
/// Puts the bytes of a tenant's files into its export, one <c>files/{id}</c> entry each. The rows of the files are
/// written by the host as stored.
/// </summary>
/// <remarks>
/// Runs in a scope opened for the tenant, so the file store reads the tenant's own rows and its own storage (a
/// tenant may keep its files in a bucket of its own). Originals only: a resized copy is regenerated. A file whose
/// bytes are gone is named as missing and the export goes on. The export runs in slices, so this stops at a file
/// boundary when asked and an entry already written is not written again.
/// </remarks>
internal sealed class FilesExportContributor(IDocumentSession session, IFileStore files) : ITenantExportContributor
{
    private const int Page = 100;

    public string Name => "files";

    public async Task<long> EstimateBytesAsync(string tenantSlug, CancellationToken cancellationToken) =>
        await session.Query<StoredFile>().Where(f => f.ParentFileId == null).SumAsync(f => f.Size, cancellationToken);

    public async Task<bool> WriteAsync(ITenantExportWriter writer, string tenantSlug, CancellationToken cancellationToken)
    {
        Guid? after = null;
        while (true)
        {
            IQueryable<StoredFile> rows = session.Query<StoredFile>().Where(f => f.ParentFileId == null);
            if (after is { } last)
            {
                rows = rows.Where(f => f.Id > last);
            }

            var page = await rows.OrderBy(f => f.Id).Take(Page).ToListAsync(cancellationToken);
            if (page.Count == 0)
            {
                return true;
            }

            foreach (var file in page)
            {
                var name = $"files/{file.Id}";
                if (writer.Has(name))
                {
                    continue;
                }

                if (writer.ShouldPause)
                {
                    return false;
                }

                await using var bytes = await files.OpenForRunAsync(file.Id, cancellationToken);
                if (bytes is null)
                {
                    writer.NoteMissing(name);
                    continue;
                }

                await writer.WriteAsync(name, (target, token) => bytes.CopyToAsync(target, token), cancellationToken);
            }

            after = page[^1].Id;
        }
    }
}
