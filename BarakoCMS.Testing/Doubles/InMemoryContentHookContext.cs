using System.Reflection;
using barakoCMS.Core.Interfaces;

namespace BarakoCMS.Testing.Doubles;

/// <summary>
/// An <see cref="IContentHookContext"/> a test builds by hand, to call a hook's
/// <c>BeforeSaveAsync</c> without a host or a database.
/// </summary>
/// <remarks>
/// <para>
/// The host builds the real context from a write session, so a module cannot construct that one.
/// This one holds what the hook is told in properties: set <see cref="Data"/>, <see cref="EntryId"/>
/// and <see cref="Existing"/> to say which write it is, and add the other entries the hook reads to
/// <see cref="Reader"/>.
/// </para>
/// <para>
/// It does not take a lock: <see cref="LockAsync"/> records the key in <see cref="Locks"/> and
/// returns, so a test can check that the hook asked for the lock it should. <see cref="Store{T}"/>
/// and <see cref="LoadAsync{T}"/> keep documents in memory for the length of the context. A write
/// that must be serialised against another one is a test for <c>BarakoTestHost</c>, not for this.
/// </para>
/// </remarks>
public sealed class InMemoryContentHookContext(string contentType) : IContentHookContext
{
    private readonly List<string> _locks = [];
    private readonly Dictionary<(Type Type, Guid Id), object> _documents = [];

    public string ContentType { get; } = contentType;

    /// <summary>The data being written. The hook may change it, as it may on the host.</summary>
    public Dictionary<string, object> Data { get; init; } = [];

    /// <summary>The entry's data before this write; null on create.</summary>
    public IReadOnlyDictionary<string, object>? Existing { get; init; }

    /// <summary>The id of the entry being written; null on create.</summary>
    public Guid? EntryId { get; init; }

    public Guid UserId { get; init; } = Guid.NewGuid();

    /// <summary>True for a create, the default. Set it to false, with <see cref="EntryId"/>, for an update.</summary>
    public bool IsCreate { get; init; } = true;

    /// <summary>The entries the hook can read. Add to it before calling the hook.</summary>
    public InMemoryContentReader Reader { get; init; } = new();

    IContentReader IContentHookContext.Reader => Reader;

    public ContentTransition? Transition { get; init; }

    /// <summary>The keys the hook asked <see cref="LockAsync"/> for, in order.</summary>
    public IReadOnlyList<string> Locks => _locks;

    /// <summary>The documents the hook stored, in the order stored.</summary>
    public IReadOnlyCollection<object> Stored => _documents.Values;

    public Task LockAsync(string key, CancellationToken cancellationToken)
    {
        _locks.Add(key);
        return Task.CompletedTask;
    }

    public Task<T?> LoadAsync<T>(Guid id, CancellationToken cancellationToken) where T : class =>
        Task.FromResult(_documents.TryGetValue((typeof(T), id), out var document) ? (T)document : null);

    /// <summary>
    /// Keeps the document for <see cref="LoadAsync{T}"/>. An empty id is given a new one, as the host does.
    /// </summary>
    public void Store<T>(T document) where T : class
    {
        ArgumentNullException.ThrowIfNull(document);
        var property = typeof(T).GetProperty("Id", BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"{typeof(T).Name} has no public Id.");
        if (property.PropertyType != typeof(Guid))
        {
            throw new InvalidOperationException($"{typeof(T).Name}.Id is not a Guid.");
        }

        var id = (Guid)property.GetValue(document)!;
        if (id == Guid.Empty)
        {
            id = Guid.NewGuid();
            property.SetValue(document, id);
        }

        _documents[(typeof(T), id)] = document;
    }
}
