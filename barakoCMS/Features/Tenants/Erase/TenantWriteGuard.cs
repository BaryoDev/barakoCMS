using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>Why a write to a tenant was refused: 404 for a tenant that is gone or erased, 409 otherwise.</summary>
/// <param name="Status">The status to answer with.</param>
/// <param name="Message">What to tell the caller, or null for the 404, which has no body.</param>
internal sealed record TenantWriteRefusal(int Status, string? Message);

/// <summary>
/// Held for as long as a route writes into a tenant, so the write and an erase of that tenant do not
/// run together. The erase holds the same lock (<see cref="TenantEraser.LockKey"/>) while it walks
/// the tenant's tables, so a write that landed after the erase passed a table would leave rows behind.
/// </summary>
/// <remarks>
/// Take it after the caller's reach and the tenant are checked and before any read the write is made
/// from, and dispose it when the write is done. Under the lock the tenant row is read again, because an
/// erase may have started since the route found it: <see cref="Refusal"/> is 404 for an erased or
/// vanished tenant and 409 for one whose erase has started and not finished, or while an erase runs.
/// Behind a pooler the lock cannot be relied on, so the re-read is all there is, and an erase refuses
/// there.
/// </remarks>
internal sealed class TenantWriteGuard : IAsyncDisposable
{
    private AdvisoryLease? _lease;

    private TenantWriteGuard(AdvisoryLease? lease, TenantWriteRefusal? refusal, bool lockHeld = false)
    {
        _lease = lease;
        Refusal = refusal;
        LockHeld = lockHeld;
    }

    /// <summary>The refusal, or null when the write may go ahead under this guard.</summary>
    public TenantWriteRefusal? Refusal { get; }

    /// <summary>True when the refusal is that another holder has the lock, which may pass, and not a tenant that is gone or being erased.</summary>
    public bool LockHeld { get; }

    /// <summary>
    /// Takes the erase lock of <paramref name="slug"/> and reads the tenant again under it. A tenant with an import
    /// queued or running is refused with a 409, because the import writes into it between runs and holds the lock
    /// only while one run goes.
    /// </summary>
    public static Task<TenantWriteGuard> TakeAsync(IDocumentStore store, string slug, CancellationToken ct) =>
        TakeUnderLockAsync(store, slug, refuseWhileImporting: true, ct);

    /// <summary>
    /// The same as <see cref="TakeAsync"/> without the refusal for an import
    /// of the handle, for the import's own runner, which is the import.
    /// </summary>
    public static Task<TenantWriteGuard> TakeForImportAsync(IDocumentStore store, string slug, CancellationToken ct) =>
        TakeUnderLockAsync(store, slug, refuseWhileImporting: false, ct);

    private static async Task<TenantWriteGuard> TakeUnderLockAsync(IDocumentStore store, string slug, bool refuseWhileImporting, CancellationToken ct)
    {
        var lease = await AdvisoryLease.AcquireAsync(store, TenantEraser.LockKey(slug), ct);
        if (lease is null)
        {
            // The import's runner holds this lock for the length of a slice, so a write that meets it is told about the import.
            if (refuseWhileImporting && await Imports.TenantImportJobs.ActiveAsync(store, slug, ct))
            {
                return new TenantWriteGuard(null, new(409, Imports.TenantImportJobs.ActiveMessage));
            }

            return new TenantWriteGuard(null, new(409, "An erase of this tenant is running. Try again when it has finished."), lockHeld: true);
        }

        TenantWriteRefusal? refusal;
        try
        {
            refusal = await CheckAsync(store, slug, refuseWhileImporting, ct);
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }

        if (refusal is not null)
        {
            await lease.DisposeAsync();
            return new TenantWriteGuard(null, refusal);
        }

        return new TenantWriteGuard(lease, null);
    }

    /// <summary>
    /// Takes the erase lock of <paramref name="slug"/> for a handle that is being created, so the tenant row may
    /// not exist yet and is not read. The caller checks the row itself (see the import route). A held lock is the
    /// 409 refusal, as in <see cref="TakeAsync"/>.
    /// </summary>
    public static async Task<TenantWriteGuard> TakeForNewAsync(IDocumentStore store, string slug, CancellationToken ct)
    {
        var lease = await AdvisoryLease.AcquireAsync(store, TenantEraser.LockKey(slug), ct);
        return lease is null
            ? new TenantWriteGuard(null, new(409, "This handle is in use by an erase, an import or another create of it. Try again when it has finished."), lockHeld: true)
            : new TenantWriteGuard(lease, null);
    }

    private static async Task<TenantWriteRefusal?> CheckAsync(IDocumentStore store, string slug, bool refuseWhileImporting, CancellationToken ct)
    {
        await using var current = store.QuerySession();
        var latest = await current.Query<Tenant>().FirstOrDefaultAsync(x => x.Slug == slug, ct);
        if (latest is null || latest.Status == TenantStatus.Erased)
        {
            return new(404, null);
        }

        if (latest.Erasure is not null)
        {
            return new(409, "This tenant is being erased. Finish the erase with POST /api/tenants/{handle}/erase.");
        }

        return refuseWhileImporting && await Imports.TenantImportJobs.ActiveAsync(store, slug, ct)
            ? new(409, Imports.TenantImportJobs.ActiveMessage)
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is { } lease)
        {
            _lease = null;
            await lease.DisposeAsync();
        }
    }
}
