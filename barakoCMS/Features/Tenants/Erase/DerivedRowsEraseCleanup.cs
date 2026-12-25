using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>
/// Removes a tenant's rows from a table derived from its entries, once none of them are left. The
/// triggers follow the entries as they are erased, and a row they missed still names the tenant.
/// </summary>
internal abstract class DerivedRowsEraseCleanup(IDocumentStore store, string table) : ITenantEraseCleanup
{
    public abstract string Name { get; }

    public async Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        var schema = store.Options.DatabaseSchemaName;
        foreach (var partition in TenantRowSource.PartitionsOf(tenantSlug))
        {
            await using var session = TenantRowSource.OpenWritePartition(store, partition);
            // Nothing to remove without the table. With entries still there, the rows are still in use.
            var removable = await session.QueryAsync<bool>(
                $"select to_regclass(?) is not null and not exists (select 1 from {schema}.mt_doc_contents where tenant_id = ?)",
                cancellationToken, $"{schema}.{table}", partition);
            if (!removable.Single())
            {
                continue;
            }

            session.QueueSqlCommand($"delete from {schema}.{table} where tenant_id = ?", partition);
            await session.SaveChangesAsync(cancellationToken);
        }

        // Zero, always: these rows are derived from entries the erase has already counted.
        return 0;
    }
}
