using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Requests;

/// <summary>
/// A transaction-scoped lock on one request slug of one tenant, so create, update, delete, restore
/// and erase of the same slug run one after another.
/// </summary>
/// <remarks>
/// Each of them reads the request and writes it back. Without this, an update that loaded the
/// request before a delete committed stores it back live, and a restore racing an erase can restore
/// what was erased. The lock is taken before the read and held to the end of the save, so the read
/// sees what the one ahead of it left. An advisory lock rather than a version column, as the
/// connector slug lock is: it needs no new column, so no migration.
/// </remarks>
internal static class RequestLock
{
    internal static async Task TakeAsync(IDocumentSession session, string slug, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, Key(session.TenantId, slug));
    }

    /// <summary>Takes the slug's lock, then reads the live request, so the read sees what the writer ahead left.</summary>
    internal static async Task<RequestDefinition?> LoadLiveAsync(IDocumentSession session, string slug, CancellationToken ct)
    {
        await TakeAsync(session, slug, ct);
        return await session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
    }

    internal static string Key(string tenantId, string slug) =>
        $"barakocms:request:{tenantId}:{slug.ToLowerInvariant()}";
}
