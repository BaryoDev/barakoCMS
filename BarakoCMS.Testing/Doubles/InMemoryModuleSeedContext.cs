using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using barakoCMS.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace BarakoCMS.Testing.Doubles;

/// <summary>
/// An <see cref="IModuleSeedContext"/> a test builds by hand, to run a module's
/// <c>SeedAsync</c> without a host or a database.
/// </summary>
/// <remarks>
/// <para>
/// The host builds the real context around a database session, so a module cannot construct that
/// one. This one keeps what the seed adds in lists a test can read: <see cref="Reader"/> holds the
/// content and content types the seed finds and adds, <see cref="Roles"/> the roles it ensures, and
/// <see cref="Writer"/> the content it records.
/// </para>
/// <para>
/// Seeds are idempotent, so run <c>SeedAsync</c> twice on the same context and check that the second
/// run added nothing: the <see cref="EnsureContentTypeAsync"/> and <see cref="EnsureRoleAsync"/>
/// answers are false when the thing was already there.
/// </para>
/// </remarks>
public sealed class InMemoryModuleSeedContext : IModuleSeedContext
{
    private readonly List<SeededRole> _roles = [];

    /// <param name="services">
    /// What <see cref="Services"/> resolves, for a seed that reads options or a service. Empty when
    /// none is given.
    /// </param>
    public InMemoryModuleSeedContext(IServiceProvider? services = null)
    {
        Services = services ?? new ServiceCollection().BuildServiceProvider();
        Writer = new InMemoryContentWriter(Reader);
    }

    public IServiceProvider Services { get; }

    /// <summary>The content and content type definitions the seed can read, and the ones it added.</summary>
    public InMemoryContentReader Reader { get; } = new();

    /// <summary>The roles the seed ensured, in order.</summary>
    public IReadOnlyList<SeededRole> Roles => _roles;

    /// <summary>Records what the seed writes. Content it creates is added to <see cref="Reader"/>.</summary>
    public InMemoryContentWriter Writer { get; }

    IContentReader IModuleSeedContext.Reader => Reader;

    IContentWriter IModuleSeedContext.Writer => Writer;

    public Task<bool> EnsureContentTypeAsync(ContentTypeDefinition definition, CancellationToken cancellationToken) =>
        Task.FromResult(Reader.Add(definition));

    public Task<bool> EnsureRoleAsync(Guid id, string name, string description, CancellationToken cancellationToken)
    {
        var found = _roles.Any(r => r.Id == id) || _roles.Any(r => string.Equals(r.Name, name, StringComparison.Ordinal));
        if (!found)
        {
            _roles.Add(new SeededRole(id, name, description));
        }

        return Task.FromResult(!found);
    }
}

/// <summary>A role a seed asked <see cref="InMemoryModuleSeedContext"/> to ensure.</summary>
public sealed record SeededRole(Guid Id, string Name, string Description);

/// <summary>
/// An <see cref="IContentWriter"/> that records what it is given. A created entry is added to the
/// reader it was built with, so a later read in the same seed finds it. An appended event is
/// recorded and not applied.
/// </summary>
public sealed class InMemoryContentWriter(InMemoryContentReader reader) : IContentWriter
{
    private readonly List<object> _events = [];

    /// <summary>Every event recorded, in order.</summary>
    public IReadOnlyList<object> Events => _events;

    public Task AppendOptimisticAsync(Content content, IReadOnlyList<object> events, CancellationToken cancellationToken)
    {
        _events.AddRange(events);
        return Task.CompletedTask;
    }

    public Task<Content> CreateAsync(barakoCMS.Events.ContentCreated @event, CancellationToken cancellationToken)
    {
        var content = new Content();
        content.Apply(@event, @event.OccurredAt);
        reader.Add(content);
        _events.Add(@event);
        return Task.FromResult(content);
    }

    public Task AppendAsync(Content content, object @event, CancellationToken cancellationToken)
    {
        _events.Add(@event);
        return Task.CompletedTask;
    }

    public Task AppendAsync(Content content, IReadOnlyList<object> events, long? expectedVersion, CancellationToken cancellationToken)
    {
        _events.AddRange(events);
        return Task.CompletedTask;
    }
}
