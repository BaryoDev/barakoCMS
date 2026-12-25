using barakoCMS.Infrastructure.Schema;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>A tenant's search signature rows that no trigger removed.</summary>
internal sealed class SearchSignaturesEraseCleanup(IDocumentStore store)
    : DerivedRowsEraseCleanup(store, SearchSignatures.Table)
{
    public override string Name => "search signatures";
}
