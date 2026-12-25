using Marten;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// The Marten version of a stored entry of the session's tenant, or null when it holds no such entry.
/// The statement names both columns of the primary key, (tenant_id, id), so it reads the same few
/// pages however many entries there are. <c>MetadataForAsync</c> reads the whole key index for that
/// one row. It runs on the session's connection, so inside its transaction.
/// </summary>
internal static class EntryVersion
{
    public static async Task<Guid?> ReadAsync(IQuerySession session, Guid id, CancellationToken ct)
    {
        var schema = session.DocumentStore.Options.DatabaseSchemaName;
        var found = await session.QueryAsync<Guid>(
            $"select mt_version from {schema}.mt_doc_contents where tenant_id = ? and id = ?",
            ct, session.TenantId, id);
        return found.Count == 0 ? null : found[0];
    }
}
