using barakoCMS.Core.Hooks;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The parent hook takes its advisory lock on the write's own session, inside the transaction the
/// write commits, without a public Marten-typed member on the context (issue #1383). The race test
/// in ParentReferenceHookTests shows two writers contending. These show which lock is taken, in
/// which mode, on whose transaction, and that the commit releases it.
/// </summary>
[Collection("Integration2")]
public class ParentReferenceLockTests
{
    private const string Field = "ParentPage";

    private readonly IntegrationTestFixture _factory;

    public ParentReferenceLockTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewType() => $"parentlock-{Guid.NewGuid():N}";

    private static ContentLifecycleContext ContextFor(IDocumentSession session, string type, Guid id, Guid parent, bool keepsParent) =>
        new(session)
        {
            ContentType = type,
            EntryId = id,
            Data = new Dictionary<string, object> { [Field] = parent.ToString() },
            Existing = keepsParent
                ? new Dictionary<string, object> { [Field] = parent.ToString() }
                : new Dictionary<string, object>(),
            UserId = Guid.NewGuid(),
            Transition = new ContentTransition("publish", "Draft", "Published"),
        };

    private static async Task StoreAsync(IDocumentSession session, string type, Guid id, Guid? parent)
    {
        var data = new Dictionary<string, object>();
        if (parent is { } p)
        {
            data[Field] = p.ToString();
        }

        session.Store(new Content { Id = id, ContentType = type, Data = data });
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The modes in which a backend holds the advisory lock this key hashes to, as pg_locks shows them.</summary>
    private static async Task<IReadOnlyList<string>> HeldModesAsync(IDocumentStore store, int backend, string key)
    {
        await using var watcher = store.LightweightSession();
        var modes = await watcher.QueryAsync<string>(
            "select mode from pg_locks where locktype = 'advisory' and objsubid = 1 and granted and pid = ? "
            + "and ((classid::bigint << 32) | objid::bigint) = hashtextextended(?, 0) order by mode",
            Ct, backend, key);
        return modes.ToList();
    }

    private static string KeyFor(IDocumentSession session, string type) =>
        $"barakocms:parent-reference:{session.TenantId}:{type.ToLowerInvariant()}:{Field.ToLowerInvariant()}";

    /// <summary>
    /// The stored entry, read into the writing session the way the update endpoint does, so the session
    /// holds the committed version and its save is a real edit, not a second insert of the same id.
    /// The read runs outside any transaction, before the hook opens the write's own.
    /// </summary>
    private static async Task<Content> LoadForWriteAsync(IDocumentSession write, Guid id)
    {
        var stored = (await write.LoadAsync<Content>(id, Ct))!;
        write.UpdateExpectedVersion(stored, (await write.MetadataForAsync(stored, Ct)).CurrentVersion);
        return stored;
    }

    private async Task<(IReadOnlyList<string> Errors, int Backend)> CheckAsync(
        IDocumentSession session, string type, Guid id, Guid parent, bool keepsParent)
    {
        var context = ContextFor(session, type, id, parent, keepsParent);
        var errors = await new ParentReferenceHook(type, Field, 5).CheckAsync(context, id, Ct);

        // After the hook returns and before the write commits: the same session, so the same
        // connection, so the backend that would hold the lock if the transaction is open.
        var backend = (await session.QueryAsync<int>("select pg_backend_pid()", Ct)).Single();
        return (errors, backend);
    }

    [Fact]
    public async Task A_move_holds_the_exclusive_lock_on_the_write_transaction_until_it_commits()
    {
        var type = NewType();
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var (parent, child) = (Guid.NewGuid(), Guid.NewGuid());
        await using var setup = store.LightweightSession();
        await StoreAsync(setup, type, parent, null);
        await StoreAsync(setup, type, child, null);

        await using var write = store.LightweightSession();
        var stored = await LoadForWriteAsync(write, child);
        var (errors, backend) = await CheckAsync(write, type, child, parent, keepsParent: false);

        errors.Should().BeEmpty();
        (await HeldModesAsync(store, backend, KeyFor(write, type)))
            .Should().BeEquivalentTo(new[] { "ExclusiveLock" }, "a move takes the exclusive lock and nothing else on that key, and holds it after the hook returns");

        stored.Data[Field] = parent.ToString();
        write.Store(stored);
        await write.SaveChangesAsync(Ct);

        (await HeldModesAsync(store, backend, KeyFor(write, type)))
            .Should().BeEmpty("the commit of the write's transaction releases the lock");
    }

    [Fact]
    public async Task An_edit_that_keeps_its_parent_holds_only_the_shared_lock_until_it_commits()
    {
        var type = NewType();
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        var (parent, child) = (Guid.NewGuid(), Guid.NewGuid());
        await using var setup = store.LightweightSession();
        await StoreAsync(setup, type, parent, null);
        await StoreAsync(setup, type, child, parent);

        await using var write = store.LightweightSession();
        var stored = await LoadForWriteAsync(write, child);
        var (errors, backend) = await CheckAsync(write, type, child, parent, keepsParent: true);

        errors.Should().BeEmpty();
        (await HeldModesAsync(store, backend, KeyFor(write, type)))
            .Should().BeEquivalentTo(new[] { "ShareLock" }, "an edit that keeps the committed parent is not walked, so it never asks for the exclusive lock");

        stored.Data[Field] = parent.ToString();
        write.Store(stored);
        await write.SaveChangesAsync(Ct);

        (await HeldModesAsync(store, backend, KeyFor(write, type)))
            .Should().BeEmpty("the commit of the write's transaction releases the lock");
    }

    [Fact]
    public async Task The_host_session_of_a_context_is_the_session_it_was_built_with()
    {
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();

        ContextFor(session, NewType(), Guid.NewGuid(), Guid.NewGuid(), keepsParent: false)
            .WriteSession.Should().BeSameAs(session);
    }

    [Fact]
    public async Task A_context_for_another_entry_id_is_the_same_write_under_that_id()
    {
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        var original = ContextFor(session, NewType(), Guid.NewGuid(), Guid.NewGuid(), keepsParent: true);
        var minted = Guid.NewGuid();

        var copy = original.WithEntryId(minted);

        copy.EntryId.Should().Be(minted);
        copy.WriteSession.Should().BeSameAs(session);
        copy.Data.Should().BeSameAs(original.Data, "the walk checks the data that will be persisted, not a copy of it");
        copy.Existing.Should().BeSameAs(original.Existing);
        copy.ContentType.Should().Be(original.ContentType);
        copy.UserId.Should().Be(original.UserId);
        copy.Transition.Should().Be(original.Transition).And.NotBeNull();
    }

    [Fact]
    public async Task A_context_for_another_entry_id_copies_every_settable_property_but_the_id()
    {
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        var original = ContextFor(session, NewType(), Guid.NewGuid(), Guid.NewGuid(), keepsParent: true);

        var copy = original.WithEntryId(Guid.NewGuid());

        var settable = typeof(ContentLifecycleContext)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.SetMethod is { IsPublic: true })
            .ToList();
        settable.Should().NotBeEmpty();
        foreach (var property in settable)
        {
            var value = property.GetValue(original);
            value.Should().NotBeNull($"{property.Name} must be given a value in ContextFor, or this test cannot see it dropped");
            if (value is Guid guid)
            {
                guid.Should().NotBe(Guid.Empty, $"{property.Name} must be given a value in ContextFor");
            }

            if (property.Name == nameof(ContentLifecycleContext.EntryId))
            {
                property.GetValue(copy).Should().NotBe(value, "the copy exists to carry another id");
            }
            else if (property.PropertyType.IsValueType)
            {
                property.GetValue(copy).Should().Be(value, $"{property.Name} is carried over");
            }
            else
            {
                property.GetValue(copy).Should().BeSameAs(value, $"{property.Name} is carried over, not rebuilt");
            }
        }

        copy.WriteSession.Should().BeSameAs(original.WriteSession, "the walk has to run in the write's own transaction");
    }
}
