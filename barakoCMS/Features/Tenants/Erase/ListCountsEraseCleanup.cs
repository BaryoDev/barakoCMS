using barakoCMS.Infrastructure.Schema;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>A tenant's stored list totals, which the triggers bring to zero and leave behind.</summary>
internal sealed class ListCountsEraseCleanup(IDocumentStore store) : DerivedRowsEraseCleanup(store, ListTotals.Table)
{
    public override string Name => "stored list totals";
}
