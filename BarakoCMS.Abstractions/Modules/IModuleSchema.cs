using System.Linq.Expressions;
using JasperFx.Events.Projections;
using Marten;
using Marten.Events.Projections;

namespace barakoCMS.Modules;

/// <summary>
/// The slice of Marten's schema a module is allowed to configure: its own document types, and
/// nothing else.
/// </summary>
/// <remarks>
/// Replaces handing modules the raw <see cref="StoreOptions"/>, which is the same instance core
/// configured. With that, a module could re-map <c>Content</c>, change tenancy, add an index to
/// <c>mt_doc_contents</c> or alter the event store, and neither core nor the operator would know.
///
/// The restriction is ownership, not a whitelist: a module may configure any type from an assembly
/// it ships. That covers a module which keeps its models in a separate assembly, while still
/// refusing anything belonging to core or to another module.
///
/// Narrowed while every caller was first-party. Once a third-party module has been written against
/// the wider surface, taking it back costs a major version.
/// </remarks>
public interface IModuleSchema
{
    /// <summary>
    /// Configure one of the module's own document types. Returns Marten's own mapping expression,
    /// so <c>.Index(...)</c> and the rest chain exactly as before.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The type belongs to core or to another module.
    /// </exception>
    MartenRegistry.DocumentMappingExpression<T> For<T>();

    /// <summary>
    /// Register one of the module's own event types. Stored under the alias
    /// <c>{module}.{event}</c>, for example <c>queue.ticket_issued</c>, so two modules can each
    /// have a <c>TicketIssued</c> and the name a client sees in the change feed does not move when
    /// the class is renamed or moved to another namespace.
    /// </summary>
    /// <exception cref="InvalidOperationException">The type belongs to core or to another module.</exception>
    void AddEventType<TEvent>() where TEvent : class =>
        throw new NotSupportedException(
            "This host does not let modules register event types. It needs barakoCMS 4.9 or later.");

    /// <summary>
    /// Register one of the module's own projections. The projection and the document it writes must
    /// both come from the module's own assemblies.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The projection, or the document it projects into, belongs to core or to another module.
    /// </exception>
    void AddProjection<TProjection>(ProjectionLifecycle lifecycle)
        where TProjection : ProjectionBase, IProjectionSource<IDocumentOperations, IQuerySession>, new() =>
        throw new NotSupportedException(
            "This host does not let modules register projections. It needs barakoCMS 4.9 or later.");

    /// <summary>
    /// Store the headers a caller sets on an event (<c>session.Events.Append(...)</c> then
    /// <c>SetHeader</c>) in the event's <c>headers</c> column. The setting belongs to the event
    /// store, which every module shares, so it is on for all modules once any module asks for it.
    /// Calling it twice is harmless.
    /// </summary>
    /// <remarks>
    /// Adds a <c>headers</c> column to <c>mt_events</c> and changes <c>mt_quick_append_events</c>, so
    /// a database that already exists needs the matching migration before the host starts.
    /// </remarks>
    void EnableEventHeaders() =>
        throw new NotSupportedException(
            "This host does not let modules enable event headers. It needs a barakoCMS build that has IModuleSchema.EnableEventHeaders.");

    /// <summary>
    /// Say how to find one tenant's rows of a single tenanted document the module owns, so a tenant's
    /// data can be counted, and later exported or erased, as one unit. <paramref name="rowsOf"/>
    /// turns a tenant slug into the filter that selects that tenant's rows, for example
    /// <c>slug => x => x.TenantSlug == slug</c>, or <c>slug => x => x.Id == slug</c> when the
    /// document is keyed by the slug.
    /// </summary>
    /// <remarks>
    /// A document stored per tenant (the default for a module's documents) needs nothing here, since
    /// the tenant is the partition it is stored in. Every other document type the module registers has
    /// to be declared either here or with <see cref="NotTenantOwned{T}"/>, and the host's tests fail
    /// until it is. The member takes and returns no Marten type, though the interface still has
    /// members that do (<see cref="For{T}"/> returns Marten's mapping expression).
    /// </remarks>
    /// <exception cref="InvalidOperationException">The type belongs to core or to another module.</exception>
    void TenantKeyed<T>(Func<string, Expression<Func<T, bool>>> rowsOf) where T : class =>
        throw new NotSupportedException(
            "This host does not let modules declare tenant keyed documents. It needs a barakoCMS build that has IModuleSchema.TenantKeyed.");

    /// <summary>
    /// Say that a single tenanted document the module owns holds no tenant's data, with the reason in
    /// one line, for example "one row per user, across tenants". It is left out of a tenant's count.
    /// </summary>
    /// <remarks>
    /// Not owned by a tenant does not mean there is nothing to remove for that tenant's people. A row
    /// kept per person can hold personal data of members who belonged only to a tenant that is being
    /// erased, and removing it is a decision of its own. The tenant's count does not cover it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The type belongs to core or to another module.</exception>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is empty.</exception>
    void NotTenantOwned<T>(string reason) where T : class =>
        throw new NotSupportedException(
            "This host does not let modules declare documents that hold no tenant data. It needs a barakoCMS build that has IModuleSchema.NotTenantOwned.");

    /// <summary>
    /// Say what a tenant export does with the rows of one document type the module owns. An export
    /// writes every row the host counts for a tenant, so a type with no declaration here fails the host's
    /// tests, and an export refuses while one is missing.
    /// </summary>
    /// <param name="mode">Include writes the stored document, IncludeProjected is for the host's own types, Exclude leaves the rows out.</param>
    /// <param name="reason">Why the rows are left out. Required for <see cref="TenantExportMode.Exclude"/> and shown in the export's manifest.</param>
    /// <param name="dropFields">
    /// Top level property names left out of every row, for a secret the document holds, such as a protected
    /// key. A name the type does not have is refused. The manifest counts the rows each name was dropped from.
    /// </param>
    /// <exception cref="InvalidOperationException">The type belongs to core or to another module.</exception>
    /// <exception cref="ArgumentException">An exclusion with no reason, or a field the type does not have.</exception>
    void TenantExport<T>(TenantExportMode mode, string? reason = null, params string[] dropFields) where T : class =>
        throw new NotSupportedException(
            "This host does not let modules declare how a tenant export treats a document. It needs a barakoCMS build that has IModuleSchema.TenantExport.");
}
