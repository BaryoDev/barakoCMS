using System.Runtime.CompilerServices;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;

namespace BarakoCMS.Testing.Doubles;

/// <summary>
/// An <see cref="IContentReader"/> over a list, for a unit test of a hook or a seeder that reads
/// other entries. Nothing is stored anywhere else: add the entries the code under test should find.
/// </summary>
/// <remarks>
/// Content types are matched by name without regard to case, as the host does. Entries come back
/// in the order they were added.
/// </remarks>
public sealed class InMemoryContentReader : IContentReader
{
    private readonly List<Content> _contents = [];
    private readonly Dictionary<string, ContentTypeDefinition> _types = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every entry added, of every content type.</summary>
    public IReadOnlyList<Content> Contents => _contents;

    /// <summary>Every content type definition added.</summary>
    public IReadOnlyCollection<ContentTypeDefinition> ContentTypes => _types.Values;

    /// <summary>Adds an entry for the reader to return.</summary>
    public InMemoryContentReader Add(Content content)
    {
        ArgumentNullException.ThrowIfNull(content);
        _contents.Add(content);
        return this;
    }

    /// <summary>Adds an entry of <paramref name="contentType"/> with the given data and returns it.</summary>
    public Content Add(string contentType, Dictionary<string, object> data, Guid? id = null)
    {
        var content = new Content { Id = id ?? Guid.NewGuid(), ContentType = contentType, Data = data };
        _contents.Add(content);
        return content;
    }

    /// <summary>
    /// Adds a content type definition for <see cref="GetContentTypeAsync"/> to find. A second one of
    /// the same name is ignored, as the host leaves an existing definition alone.
    /// </summary>
    /// <returns>True when the definition was added.</returns>
    public bool Add(ContentTypeDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return _types.TryAdd(definition.Name, definition);
    }

    public Task<Content?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        Task.FromResult(_contents.FirstOrDefault(c => c.Id == id));

    public Task<IReadOnlyList<Content>> ListAsync(string contentType, int skip, int take, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Content>>(Of(contentType).Skip(skip).Take(take).ToList());

    public Task<int> CountAsync(string contentType, CancellationToken cancellationToken) =>
        Task.FromResult(Of(contentType).Count());

    public async IAsyncEnumerable<Content> ReadAllAsync(
        string contentType, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        foreach (var content in Of(contentType).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return content;
        }
    }

    public Task<ContentTypeDefinition?> GetContentTypeAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult(_types.GetValueOrDefault(name));

    private IEnumerable<Content> Of(string contentType) =>
        _contents.Where(c => string.Equals(c.ContentType, contentType, StringComparison.OrdinalIgnoreCase));
}
