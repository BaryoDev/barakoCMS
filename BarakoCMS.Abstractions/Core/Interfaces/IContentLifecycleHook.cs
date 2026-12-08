using Marten;

namespace barakoCMS.Core.Interfaces;

/// <summary>
/// What a hook is given: the entry being written, and whether this is a create or an update.
/// <see cref="Data"/> is the live dictionary that will be persisted — a hook may enrich it (assign a
/// derived field, stamp a sequence number) as well as reject the write.
/// </summary>
public sealed class ContentLifecycleContext : IContentHookContext
{
    public required string ContentType { get; init; }
    public required Dictionary<string, object> Data { get; init; }

    /// <summary>The entry's existing data on update; null on create.</summary>
    public IReadOnlyDictionary<string, object>? Existing { get; init; }

    /// <summary>
    /// The id of the entry being written; null on create, because the id does not exist until the
    /// write is accepted. A rule about the entry's own identity needs this: a parent reference cannot
    /// be checked for self-reference, nor its ancestor chain walked for a cycle, from the data alone.
    /// </summary>
    public Guid? EntryId { get; init; }

    /// <summary>
    /// The request's Marten session — the same scoped instance the endpoint will commit. Rules use it
    /// to read other documents ("does this account exist?"), and anything a hook stores through it
    /// commits atomically with the content write, which is what lets a hook safely allocate a
    /// sequence number without a second transaction that could leave a gap.
    /// </summary>
    [Obsolete("Use IContentHookContext.Reader, which names no Marten type. Removal planned for barakoCMS 6.0.0.")]
    public required IDocumentSession Session { get; init; }

    public required Guid UserId { get; init; }

    public bool IsCreate => Existing is null;

    IContentReader IContentHookContext.Reader =>
#pragma warning disable CS0618
        _reader ??= new SessionContentReader(Session);
#pragma warning restore CS0618

    private IContentReader? _reader;

    /// <summary>
    /// The write's own session, for the host's built-in hooks only. They take an advisory lock in
    /// shared and then exclusive mode and walk the tree on the connection and in the transaction the
    /// write commits, which <see cref="IContentHookContext.LockAsync"/> (exclusive only, its own key)
    /// and the reader (no tree queries) do not express. Internal, so a module cannot reach it.
    /// </summary>
    internal IDocumentSession WriteSession =>
#pragma warning disable CS0618
        Session;
#pragma warning restore CS0618

    /// <summary>
    /// The same write under another entry id, on the same session, for a walk that checks a create
    /// under an id minted for the purpose.
    /// </summary>
    internal ContentLifecycleContext WithEntryId(Guid entryId) =>
        new()
        {
            ContentType = ContentType,
            Data = Data,
            Existing = Existing,
            EntryId = entryId,
#pragma warning disable CS0618
            Session = Session,
#pragma warning restore CS0618
            UserId = UserId,
            Transition = Transition,
        };

    async Task IContentHookContext.LockAsync(string key, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

#pragma warning disable CS0618
        var session = Session;
#pragma warning restore CS0618

        // The transaction is the one SaveChangesAsync commits, so the lock lives exactly as long as
        // the write. The tenant is length-prefixed so no tenant and key pair can spell another's.
        await session.BeginTransactionAsync(cancellationToken);
        var tenant = session.TenantId;
        var lockKey = $"barakocms:hook-lock:{tenant.Length}:{tenant}:{key}";
        await session.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", cancellationToken, lockKey);
    }

    async Task<T?> IContentHookContext.LoadAsync<T>(Guid id, CancellationToken cancellationToken) where T : class
    {
        RefuseCoreType(typeof(T));

#pragma warning disable CS0618
        var session = Session;
#pragma warning restore CS0618

        // A document stored earlier in this unit of work is only staged, and the database has not seen
        // it. The session knows what is staged, so every context on it, whichever entry's hooks it
        // serves, answers the same. Once a save or an eject clears the staging the row is read.
        var idProperty = IdProperty(typeof(T));
        if (idProperty is not null)
        {
            var staged = session.PendingChanges.AllChangedFor<T>()
                .LastOrDefault(d => (Guid)idProperty.GetValue(d)! == id);
            if (staged is not null)
            {
                return staged;
            }
        }

        return await session.LoadAsync<T>(id, cancellationToken);
    }

    void IContentHookContext.Store<T>(T document) where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        RefuseCoreType(typeof(T));

        if (IdProperty(typeof(T)) is null)
        {
            throw new ArgumentException($"{typeof(T).Name} needs a readable Guid Id property.", nameof(document));
        }

#pragma warning disable CS0618
        Session.Store(document);
#pragma warning restore CS0618
    }

    private static System.Reflection.PropertyInfo? IdProperty(Type type)
    {
        var property = type.GetProperty("Id");
        return property is { CanRead: true } && property.PropertyType == typeof(Guid) ? property : null;
    }

    // The core's own documents (roles, users, content types) are not a hook's to read or write through
    // this: the context is for the hook's own documents, not a general store.
    private static void RefuseCoreType(Type type)
    {
        if (type.Assembly.GetName().Name is "barakoCMS" or "BarakoCMS.Abstractions")
        {
            throw new InvalidOperationException(
                $"{type.Name} is a core document, so a hook cannot load or store it through its context. "
                + "Use a document type the module declares.");
        }
    }

    /// <summary>
    /// The lifecycle transition this write is, with its name and the states it moves between; null
    /// for a plain save. A hook picks its checks from the real move instead of a client-sent field.
    /// </summary>
    public ContentTransition? Transition { get; init; }
}

/// <summary>A lifecycle transition in progress: its declared name, and the states it leaves and enters.</summary>
public sealed record ContentTransition(string Name, string? FromState, string ToState);

/// <summary>
/// A per-content-type rule that runs inside the generic content write pipeline, so a domain with real
/// invariants doesn't need its own bespoke endpoint to be modelled as a content type.
///
/// This is the mechanism that makes "if it can be a content type, it should be" hold for domains
/// like a ledger: the schema validator can express "Amount is a decimal", but not "total debits
/// must equal total credits" or "assign the next sequential entry number". Those live here, next to
/// the module that owns them, while the entry itself stays ordinary content — queryable, permissioned
/// and delivered through the same generic endpoints as everything else.
///
/// Hooks are registered in DI like workflow actions (<c>services.AddScoped&lt;IContentLifecycleHook,
/// MyHook&gt;()</c>), so a module contributes rules without core knowing the module exists. Every hook
/// whose <see cref="ContentType"/> matches the entry being written runs before it is persisted;
/// returning any error aborts the write. The writes that run hooks are the content create, update and
/// rollback endpoints, and the <c>UpdateField</c> workflow action when it sets a data field.
/// </summary>
public interface IContentLifecycleHook
{
    /// <summary>
    /// The content type this hook guards, matched case-insensitively, or <see cref="AnyType"/> for a
    /// hook that decides per write which types it guards.
    /// </summary>
    string ContentType { get; }

    /// <summary>
    /// The <see cref="ContentType"/> of a hook run for every type, which then returns no errors for
    /// a type it does not guard. For a rule whose type is tenant data rather than code.
    /// </summary>
    const string AnyType = "*";

    /// <summary>
    /// Validate and optionally enrich <see cref="ContentLifecycleContext.Data"/>. Return an empty
    /// list to allow the write; any returned message rejects it and is surfaced to the caller.
    /// </summary>
    [Obsolete("Override BeforeSaveAsync(IContentHookContext, CancellationToken), which names no Marten type. "
              + "Removal planned for barakoCMS 6.0.0.")]
    Task<IReadOnlyList<string>> OnBeforeSaveAsync(ContentLifecycleContext context, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>
    /// The same check through barakoCMS types only. This is the member the host calls.
    /// </summary>
    /// <remarks>
    /// The default calls <see cref="OnBeforeSaveAsync"/>, so a hook written before this existed runs
    /// unchanged. A new hook overrides this one and leaves the other alone.
    /// </remarks>
    Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context is not ContentLifecycleContext host)
        {
            throw new NotSupportedException(
                "This hook implements the Marten-typed OnBeforeSaveAsync, which needs the host's own context.");
        }

#pragma warning disable CS0618 // the default exists so a hook written before this member still runs
        return OnBeforeSaveAsync(host, ct);
#pragma warning restore CS0618
    }
}
