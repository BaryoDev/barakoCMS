using Marten;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// A transaction-scoped lock on one soft-deleted admin object, so a restore, an erase and the
/// retention sweep of the same object run one after another.
/// </summary>
/// <remarks>
/// The same idea as <c>ConnectorLock</c> and <c>RequestLock</c>, for the types that had none: a
/// role, a user group and a saved query. Without it a restore that cleared the marker after the
/// sweep had read the object as deleted would be followed by the sweep erasing a live object. The
/// lock is taken before the read and held to the end of the save, so whoever comes second reads what
/// the first left and answers on that. An advisory lock rather than a version column, so no migration.
/// A role is stored once for the deployment and ids are unique, so a role and a group are keyed by id
/// alone: the sweep opens its own sessions and a route's session may name a different tenant.
/// </remarks>
internal static class DeletedObjectLock
{
    internal static async Task TakeAsync(IDocumentSession session, string key, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        await session.QueryAsync<int>("select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", ct, key);
    }

    internal static string RoleKey(Guid id) => $"barakocms:role:{id}";

    internal static string GroupKey(Guid id) => $"barakocms:usergroup:{id}";

    internal static string QueryKey(string tenantId, string slug) =>
        $"barakocms:query:{tenantId}:{slug.ToLowerInvariant()}";
}
