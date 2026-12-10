using System.Linq.Expressions;

namespace barakoCMS.Modules;

/// <summary>
/// Where <see cref="ModuleSchema"/> sends a module's tenant declarations. The host's registry of
/// tenant documents implements it; the contract itself names no such type.
/// </summary>
internal interface ITenantDocumentSink
{
    void TenantKeyed<T>(string owner, Func<string, Expression<Func<T, bool>>> rowsOf) where T : class;

    void NotTenantOwned<T>(string owner, string reason) where T : class;

    void Export<T>(string owner, TenantExportMode mode, string? reason, IReadOnlyList<string> dropFields) where T : class;
}
