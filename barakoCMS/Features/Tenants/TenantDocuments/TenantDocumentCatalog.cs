using System.Linq.Expressions;
using barakoCMS.Modules;
using JasperFx.MultiTenancy;
using Marten;

namespace barakoCMS.Features.Tenants.TenantDocuments;

/// <summary>
/// What the host and its modules have said about the documents that are not stored per tenant: which
/// ones hold a tenant's rows and how to select them, and which hold none.
/// </summary>
/// <remarks>
/// A document stored per tenant (conjoined) needs no declaration, because the store already knows it,
/// so adding one cannot be forgotten. Every other mapped document has to be declared here, and one that
/// is not shows up in <see cref="TenantDocumentInventory.Unregistered"/>. That is what lets an erase
/// refuse to run, rather than leave a table behind, when a type was added without a decision.
/// </remarks>
internal sealed class TenantDocumentCatalog : ITenantDocumentSink
{
    private readonly object _gate = new();
    private readonly Dictionary<Type, Declaration> _declared = [];
    private readonly List<TenantRowSource> _extra = [];
    private readonly List<TenantUncountedStore> _uncounted = [];
    private readonly Dictionary<string, TenantExportPolicy> _exports = new(StringComparer.Ordinal);

    /// <summary>Why a document holds no tenant's rows, or the filter that selects them.</summary>
    private sealed record Declaration(string Owner, TenantRowSource? Source, string? Reason);

    /// <summary>Declares a single tenanted document whose rows carry the tenant, and how to select them.</summary>
    public void TenantKeyed<T>(string owner, Func<string, Expression<Func<T, bool>>> rowsOf) where T : class
    {
        ArgumentNullException.ThrowIfNull(rowsOf);

        // Called once with a stand-in, so a filter that throws or returns nothing fails here, where the
        // module declares it, and not in the middle of an erase.
        if (rowsOf("tenant") is null)
        {
            throw new ArgumentException($"The filter for {typeof(T).FullName} returned no expression.", nameof(rowsOf));
        }

        Set<T>(owner, new SlugKeyedDocumentSource<T>(rowsOf), reason: null);
    }

    /// <summary>
    /// Declares a document whose rows carry the tenant, as <see cref="TenantKeyed{T}"/> does, and whose row for a tenant has an
    /// id derived from its slug. An import accepts a row of the handle only with that id.
    /// </summary>
    public void TenantKeyedWithDerivedId<T>(string owner, Func<string, Expression<Func<T, bool>>> rowsOf, Func<string, object> idOf)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(rowsOf);
        ArgumentNullException.ThrowIfNull(idOf);
        if (rowsOf("tenant") is null || idOf("tenant") is null || typeof(T).GetProperty("Id") is null)
        {
            throw new ArgumentException($"The declaration for {typeof(T).FullName} names no filter, no id or has no Id property.", nameof(rowsOf));
        }

        Set<T>(owner, new SlugKeyedDocumentSource<T>(rowsOf, idOf), reason: null);
    }

    /// <summary>Declares a single tenanted document that holds no tenant's rows, with why.</summary>
    public void NotTenantOwned<T>(string owner, string reason) where T : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Set<T>(owner, source: null, reason);
    }

    /// <summary>Says what a tenant export does with the rows of a document, whether it is stored per tenant or keyed by a slug.</summary>
    public void Export<T>(string owner, TenantExportMode mode, string? reason, IReadOnlyList<string> dropFields) where T : class =>
        SetExport(typeof(T).FullName!, TenantExportPolicy.Validated(typeof(T), mode, reason, dropFields));

    /// <summary>A document written as stored with a redactor applied to every row, and the named properties left out.</summary>
    public void ExportRedacted<T>(
        string owner, Func<System.Text.Json.Nodes.JsonObject, IReadOnlyCollection<string>> redactor, IReadOnlyList<string> dropFields) where T : class
    {
        var checkedDrops = TenantExportPolicy.Validated(typeof(T), TenantExportMode.Include, null, dropFields);
        SetExport(typeof(T).FullName!, checkedDrops with { Redactor = redactor });
    }

    /// <summary>A document whose rows are written only when the export request asks for them, such as the audit log.</summary>
    public void ExportOnRequest<T>(string owner, string reason) where T : class =>
        SetExport(typeof(T).FullName!, TenantExportPolicy.IncludeOnRequest(reason));

    /// <summary>Says what a tenant export does with a source that is not a document, named as the walker names it.</summary>
    public void ExportSource(string sourceName, TenantExportMode mode, string? reason = null) =>
        SetExport(sourceName, TenantExportPolicy.Validated(null, mode, reason, []));

    private void SetExport(string sourceName, TenantExportPolicy policy)
    {
        lock (_gate)
        {
            _exports[sourceName] = policy;
        }
    }

    /// <summary>The event store is conjoined, so a tenant's streams are part of its data.</summary>
    public void IncludeEventStore() => AddExtra(new EventStoreSource());

    /// <summary>A table that is not a document and carries a tenant id column.</summary>
    public void IncludeTenantColumnTable(string table, string column) =>
        AddExtra(new TenantColumnTableSource(table, column));

    /// <summary>
    /// Tables that are not documents, share <paramref name="prefix"/> and end in a number, each with a tenant
    /// id column. The family may be empty, since a module makes its tables at run time.
    /// </summary>
    public void IncludeTenantColumnTableSet(string prefix, string column) =>
        AddExtra(new TenantColumnTableSetSource(prefix, column));

    /// <summary>
    /// A place a tenant's data can sit that the walker does not count, with why. Listed on the
    /// inventory so an erase handles it by name.
    /// </summary>
    public void NotCounted(string name, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        lock (_gate)
        {
            _uncounted.RemoveAll(u => u.Name == name);
            _uncounted.Add(new TenantUncountedStore(name, reason));
        }
    }

    private void Set<T>(string owner, TenantRowSource? source, string? reason)
    {
        lock (_gate)
        {
            _declared[typeof(T)] = new Declaration(owner, source, reason);
        }
    }

    private void AddExtra(TenantRowSource source)
    {
        lock (_gate)
        {
            _extra.RemoveAll(e => e.Name == source.Name);
            _extra.Add(source);
        }
    }

    /// <summary>
    /// The sources for the documents the store maps, and the mapped single tenanted documents nobody
    /// declared. Read from the store at call time, so a document registered after start is seen.
    /// <paramref name="modules"/> is what the host knows about modules that left no tables to read, so
    /// the one inventory carries it.
    /// </summary>
    public TenantDocumentInventory InventoryOf(IReadOnlyStoreOptions options, TenantModuleState modules)
    {
        Dictionary<Type, Declaration> declared;
        TenantRowSource[] extra;
        TenantUncountedStore[] uncounted;
        Dictionary<string, TenantExportPolicy> exports;
        lock (_gate)
        {
            exports = new Dictionary<string, TenantExportPolicy>(_exports, StringComparer.Ordinal);
            declared = new Dictionary<Type, Declaration>(_declared);
            extra = [.. _extra];
            uncounted = [.. _uncounted];
        }

        var sources = new List<TenantRowSource>();
        var unregistered = new List<Type>();
        var seen = new HashSet<Type>();

        foreach (var mapping in options.AllKnownDocumentTypes().OrderBy(m => m.DocumentType.FullName, StringComparer.Ordinal))
        {
            var type = mapping.DocumentType;
            seen.Add(type);

            if (mapping.TenancyStyle == TenancyStyle.Conjoined)
            {
                sources.Add(Conjoined(type));
            }
            else if (declared.TryGetValue(type, out var found))
            {
                if (found.Source is not null)
                {
                    sources.Add(found.Source);
                }
            }
            else
            {
                unregistered.Add(type);
            }
        }

        sources.AddRange(extra);

        var declarations = declared
            .Select(d => new TenantDeclaration(d.Key, d.Value.Owner, d.Value.Source is not null, d.Value.Reason))
            .OrderBy(d => d.DocumentType.FullName, StringComparer.Ordinal)
            .ToList();
        return new TenantDocumentInventory(sources, unregistered, declarations, uncounted, modules.Disabled, modules.Skipped, exports);
    }

    private static TenantRowSource Conjoined(Type type) =>
        (TenantRowSource)typeof(TenantDocumentCatalog)
            .GetMethod(nameof(ConjoinedOf), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
            .MakeGenericMethod(type)
            .Invoke(null, null)!;

    private static ConjoinedDocumentSource<T> ConjoinedOf<T>() where T : class => new();
}

/// <summary>A document a host or module declared, for tests and for anything that explains the list.</summary>
internal sealed record TenantDeclaration(Type DocumentType, string Owner, bool KeyedBySlug, string? Reason);

/// <summary>A place a tenant's data can sit that is not counted, and why.</summary>
internal sealed record TenantUncountedStore(string Name, string Reason);

/// <summary>
/// The modules whose tables are not in the store's mappings, which the host knows and the store does not.
/// </summary>
/// <param name="Disabled">Modules installed and switched off with <c>BarakoCMS:Modules:Enabled</c>.</param>
/// <param name="Skipped">
/// Libraries discovery left out: ones that could not be loaded, and ones that hold a module but are
/// not marked as module assemblies. Their modules are not registered at all.
/// </param>
internal sealed record TenantModuleState(IReadOnlyList<string> Disabled, IReadOnlyList<string> Skipped)
{
    public static TenantModuleState None { get; } = new([], []);
}

/// <summary>Every place a tenant's data lives, and what the list cannot speak for.</summary>
/// <param name="Sources">Where a tenant's rows are counted.</param>
/// <param name="Unregistered">Mapped documents nobody declared.</param>
/// <param name="Declarations">What hosts and modules declared, for tests and for explaining the list.</param>
/// <param name="NotCounted">Stores that can hold a tenant's data and are not counted, each with why.</param>
/// <param name="DisabledModules">
/// Modules the host has installed and switched off. Their schema is not registered, so their tables
/// are in no count and not in <paramref name="Unregistered"/>, and their rows come back when the
/// module is switched on again.
/// </param>
/// <param name="SkippedLibraries">
/// Libraries discovery left out. A module in one is not registered, so the walker cannot see its tables.
/// </param>
/// <param name="ExportPolicies">What a tenant export does with each source, by the source's name.</param>
internal sealed record TenantDocumentInventory(
    IReadOnlyList<TenantRowSource> Sources,
    IReadOnlyList<Type> Unregistered,
    IReadOnlyList<TenantDeclaration> Declarations,
    IReadOnlyList<TenantUncountedStore> NotCounted,
    IReadOnlyList<string> DisabledModules,
    IReadOnlyList<string> SkippedLibraries,
    IReadOnlyDictionary<string, TenantExportPolicy>? ExportPolicies = null)
{
    /// <summary>The export policy of a source, or null when nobody declared one.</summary>
    public TenantExportPolicy? ExportPolicyOf(TenantRowSource source) =>
        ExportPolicies is not null && ExportPolicies.TryGetValue(source.Name, out var policy) ? policy : null;

    /// <summary>Sources with no export policy. An export refuses while any is listed, because it cannot tell a secret from data.</summary>
    public IReadOnlyList<string> SourcesWithoutExportPolicy =>
        [.. Sources.Where(s => ExportPolicyOf(s) is null).Select(s => s.Name)];

    /// <summary>
    /// True when no table is unknown: nothing is undeclared, no module is switched off and no library
    /// was skipped. It says nothing about <see cref="NotCounted"/>, which is never empty and is
    /// judged on its own, so it is not a go-ahead to erase.
    /// </summary>
    public bool NoUnknownTables => Unregistered.Count == 0 && DisabledModules.Count == 0 && SkippedLibraries.Count == 0;
}
