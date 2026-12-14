using barakoCMS.Infrastructure.Multitenancy;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The one place that answers whether a handle has an import job that is running, and whether its newest job left it
/// in a state that must not be served. The erase, the write guard, both export routes, the tenant PUT, the seed file and
/// the import routes all ask here, so they cannot disagree.
/// </summary>
/// <remarks>
/// Every read opens a session for the handle's own partition, so a job of another handle is never seen. A handle
/// that has never had a job answers false everywhere, which is every handle until an import is started.
/// </remarks>
internal static class TenantImportJobs
{
    /// <summary>The text a refusal gives while a job is queued or running.</summary>
    public const string ActiveMessage =
        "An import of this tenant is queued or running. Let it finish, or cancel it with DELETE /api/tenants/{handle}/imports/{id}.";

    /// <summary>The text a refusal gives for a handle whose newest job did not complete.</summary>
    public const string NotCompletedMessage =
        "The newest import of this tenant has not completed, so its rows are not served or exported. If it failed or was cancelled, erase the tenant with POST /api/tenants/{handle}/erase and import again.";

    /// <summary>True when a job of the handle is queued or running.</summary>
    public static async Task<bool> ActiveAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.Query<TenantImportJob>()
            .AnyAsync(j => j.State == TenantImportState.Queued || j.State == TenantImportState.Running, ct);
    }

    /// <summary>The job of the handle that was created last, or null when it has none.</summary>
    public static async Task<TenantImportJob?> NewestAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.Query<TenantImportJob>().OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// True when the handle has a newest job and it is not Completed: queued, running, failed or cancelled. Such a
    /// handle holds part of an archive, so it is not switched Active and not exported until it is erased.
    /// </summary>
    public static async Task<bool> BlocksServingAsync(IDocumentStore store, string slug, CancellationToken ct) =>
        await NewestAsync(store, slug, ct) is { State: not TenantImportState.Completed };

    /// <summary>The handle and id of an import that is queued or running anywhere on the deployment, or null. One import runs at a time.</summary>
    public static async Task<(string Handle, Guid Id)?> ActiveAnywhereAsync(IDocumentStore store, IConfiguration configuration, CancellationToken ct)
    {
        foreach (var tenantId in await TenantPartitions.ListAsync(
                     store, configuration, "select distinct tenant_id from public.mt_doc_tenant_import_jobs", ct))
        {
            await using var session = store.QuerySession(tenantId);
            var job = await session.Query<TenantImportJob>()
                .Where(j => j.State == TenantImportState.Queued || j.State == TenantImportState.Running)
                .OrderBy(j => j.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (job is not null)
            {
                return (TenantScopes.SlugFor(tenantId), job.Id);
            }
        }

        return null;
    }
}
