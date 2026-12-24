using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>
/// Removes a tenant's stored list totals once none of its entries are left. The triggers bring them to
/// zero as the entries are erased, and the rows still name the tenant.
/// </summary>
internal sealed class ListCountsEraseCleanup(IDocumentStore store) : ITenantEraseCleanup
{
    public string Name => "stored list totals";

    public async Task<int> CleanUpAsync(string tenantSlug, int batchSize, CancellationToken cancellationToken)
    {
        var schema = store.Options.DatabaseSchemaName;
        foreach (var partition in TenantRowSource.PartitionsOf(tenantSlug))
        {
            await using var session = TenantRowSource.OpenWritePartition(store, partition);
            // Nothing to remove without the table. With entries still there, the totals are still in use.
            var removable = await session.QueryAsync<bool>(
                $"select to_regclass(?) is not null and not exists (select 1 from {schema}.mt_doc_contents where tenant_id = ?)",
                cancellationToken, $"{schema}.{ListTotals.Table}", partition);
            if (!removable.Single())
            {
                continue;
            }

            session.QueueSqlCommand($"delete from {schema}.{ListTotals.Table} where tenant_id = ?", partition);
            await session.SaveChangesAsync(cancellationToken);
        }

        // Zero, always: these rows are derived from entries the erase has already counted.
        return 0;
    }
}
