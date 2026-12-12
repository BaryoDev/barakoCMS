using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Sync;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A collection sync takes the type's lock, shared, for each row it writes, and reads the type after
/// taking it, as an entry update does.
/// </summary>
/// <remarks>
/// A race test holds the exclusive lock from a second session, as a field change that is starting
/// does, starts the sync, waits until pg_locks shows it queued on that key, then changes the stored
/// type and releases the lock. The sync cannot have read the type before the change, so what it
/// writes proves it read the type afterwards. The one wait is a bounded poll of pg_locks.
/// </remarks>
[Collection("Integration2")]
public class CollectionSyncTypeLockTests(IntegrationTestFixture fixture)
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => fixture.Services.GetRequiredService<IDocumentStore>();

    private sealed class FeedFetcher(string body) : IConnectorFetcher
    {
        public int Calls { get; private set; }

        public Task<ConnectorFetchResult> FetchAsync(Connector? connector, ComposedRequest request, int maxBytes, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ConnectorFetchResult(true, 200, 1, null, body));
        }
    }

    /// <summary>Runs <paramref name="change"/> once, right after the first entry is appended and before it is saved.</summary>
    private sealed class ChangeAfterFirstWrite(IContentWriter inner, Func<Task> change) : IContentWriter
    {
        private bool _changed;

        public Task AppendOptimisticAsync(Content content, IReadOnlyList<object> events, CancellationToken cancellationToken) =>
            inner.AppendOptimisticAsync(content, events, cancellationToken);

        public Task<Content> CreateAsync(barakoCMS.Events.ContentCreated @event, CancellationToken cancellationToken) =>
            inner.CreateAsync(@event, cancellationToken);

        public async Task AppendAsync(Content content, object @event, CancellationToken cancellationToken)
        {
            await inner.AppendAsync(content, @event, cancellationToken);
            if (!_changed)
            {
                _changed = true;
                await change();
            }
        }

        public Task AppendAsync(Content content, IReadOnlyList<object> events, long? expectedVersion, CancellationToken cancellationToken) =>
            inner.AppendAsync(content, events, expectedVersion, cancellationToken);
    }

    private static string Feed(params (string Code, string Title, string Note)[] items) =>
        "<rss><channel>"
        + string.Concat(items.Select(i =>
            $"<item><guid>{i.Code}</guid><title>{i.Title}</title><description>{i.Note}</description></item>"))
        + "</channel></rss>";

    private static CollectionSync SyncFor(string type) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Rows",
        Slug = "sync" + Guid.NewGuid().ToString("n")[..10],
        ContentType = type,
        Source = SyncSource.Feed,
        FeedUrl = "https://feed.example/rss",
        KeyField = "Code",
        FieldMap = new Dictionary<string, string> { ["Code"] = "id", ["Title"] = "title", ["Note"] = "summary" },
    };

    private async Task<string> TypeWithEntriesAsync(params (string Code, string Title, string Note)[] entries)
    {
        var type = "synclock" + Guid.NewGuid().ToString("n")[..10];
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields =
            [
                new FieldDefinition { Name = "Code", Type = "string" },
                new FieldDefinition { Name = "Title", Type = "string" },
                new FieldDefinition { Name = "Note", Type = "string" },
            ],
        });
        foreach (var (code, title, note) in entries)
        {
            session.Store(new Content
            {
                Id = CollectionSyncRunner.EntryId(type, code),
                ContentType = type,
                Status = ContentStatus.Published,
                Data = new Dictionary<string, object> { ["Code"] = code, ["Title"] = title, ["Note"] = note },
            });
        }

        await session.SaveChangesAsync(Ct);
        return type;
    }

    private async Task<(CollectionSyncOutcome Outcome, CollectionSync Sync)> RunAsync(
        string type, FeedFetcher fetcher, Action<CollectionSync>? configure = null, Func<IContentWriter, IContentWriter>? decorate = null)
    {
        using var scope = fixture.Services.CreateScope();
        var writer = scope.ServiceProvider.GetRequiredService<IContentWriter>();
        var runner = ActivatorUtilities.CreateInstance<CollectionSyncRunner>(
            scope.ServiceProvider, (IConnectorFetcher)fetcher, decorate?.Invoke(writer) ?? writer);
        var sync = SyncFor(type);
        configure?.Invoke(sync);
        return (await runner.RunAsync(sync, Ct), sync);
    }

    private async Task StoreRunningChangeAsync(string type)
    {
        using var scope = fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(RunningChange(type));
        await session.SaveChangesAsync(Ct);
    }

    private async Task<Content?> EntryAsync(string type, string code)
    {
        using var scope = fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .LoadAsync<Content>(CollectionSyncRunner.EntryId(type, code), Ct);
    }

    /// <summary>A change to the type that is running, as a field change stores it.</summary>
    private static FieldChange RunningChange(string type) => new()
    {
        Id = Guid.NewGuid(), ContentType = type, Field = "Title", Kind = FieldChangeKind.Rename,
        NewName = "Heading", State = FieldChangeState.Running, Total = 1,
        StartedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    private string KeyFor(string type)
    {
        using var scope = fixture.Services.CreateScope();
        return FieldChanges.TypeLockKey(scope.ServiceProvider.GetRequiredService<IDocumentSession>().TenantId, type);
    }

    /// <summary>How many sessions hold, or are queued for, the type's lock in a mode that matches.</summary>
    private async Task<long> LocksAsync(string type, bool granted, string mode = "%")
    {
        await using var connection = Store.Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var count = connection.CreateCommand();

        // A bigint advisory key is stored as its high half in classid and its low half in objid.
        count.CommandText = """
            select count(*) from pg_locks
            where locktype = 'advisory' and objsubid = 1 and granted = @granted and mode like @mode
              and classid = ((hashtextextended(@name, 0) >> 32) & 4294967295)::oid
              and objid = (hashtextextended(@name, 0) & 4294967295)::oid
            """;
        count.Parameters.AddWithValue("granted", granted);
        count.Parameters.AddWithValue("mode", mode);
        count.Parameters.AddWithValue("name", KeyFor(type));
        return (long)(await count.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Returns once a session is queued for the type's lock, or at once with false when <paramref name="run"/> ended first.</summary>
    private async Task<bool> QueuedBeforeAsync(string type, Task run)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(Limit);
        while (await LocksAsync(type, granted: false) < 1)
        {
            if (run.IsCompleted)
            {
                return false;
            }

            limit.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        return true;
    }

    [Fact]
    public async Task A_sync_waits_for_a_field_change_starting_on_its_type_and_writes_nothing_once_it_runs()
    {
        var type = await TypeWithEntriesAsync(("a1", "old", "old note"));
        var fetcher = new FeedFetcher(Feed(("a1", "new", "new note")));

        using var scope = fixture.Services.CreateScope();
        var starting = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        await FieldChanges.LockTypeAsync(starting, type, Ct);
        starting.Store(RunningChange(type));

        // The change is stored as running but not committed, so only the lock keeps the sync out.
        var run = Task.Run(() => RunAsync(type, fetcher), Ct);
        (await QueuedBeforeAsync(type, run)).Should().BeTrue("the sync is queued behind the exclusive lock, not past it");
        run.IsCompleted.Should().BeFalse();
        (await EntryAsync(type, "a1"))!.Data["Title"].ToString().Should().Be("old");

        await starting.SaveChangesAsync(Ct);
        var (outcome, sync) = await run.WaitAsync(Limit, Ct);

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain("field change running");
        sync.LastError.Should().Contain("field change running", "the skipped run is recorded on the sync");
        sync.ConsecutiveFailures.Should().Be(1);
        sync.LastRunAt.Should().NotBeNull("the next run is due after its interval, not at once");
        var entry = (await EntryAsync(type, "a1"))!;
        entry.Data["Title"].ToString().Should().Be("old");
        entry.Data["Note"].ToString().Should().Be("old note");
    }

    [Fact]
    public async Task A_sync_does_not_ask_the_provider_while_a_field_change_runs()
    {
        var type = await TypeWithEntriesAsync(("b1", "old", "old note"));
        await StoreRunningChangeAsync(type);

        var fetcher = new FeedFetcher(Feed(("b1", "new", "new note")));
        var (outcome, sync) = await RunAsync(type, fetcher);

        outcome.Succeeded.Should().BeFalse();
        sync.LastError.Should().Contain("field change running");
        fetcher.Calls.Should().Be(0);
        (await EntryAsync(type, "b1"))!.Data["Title"].ToString().Should().Be("old");
    }

    [Fact]
    public async Task A_sync_after_a_rename_maps_its_rows_with_the_new_type()
    {
        var type = await TypeWithEntriesAsync(("c1", "old", "old note"));
        var fetcher = new FeedFetcher(Feed(("c1", "new", "new note")));

        Task<(CollectionSyncOutcome Outcome, CollectionSync Sync)> run;
        using (var scope = fixture.Services.CreateScope())
        {
            await FieldChanges.LockTypeAsync(scope.ServiceProvider.GetRequiredService<IDocumentSession>(), type, Ct);

            run = Task.Run(() => RunAsync(type, fetcher), Ct);
            (await QueuedBeforeAsync(type, run)).Should().BeTrue("the sync is queued behind the exclusive lock, not past it");

            // The rename a change makes: the definition and the entry, committed while the sync waits.
            using var change = fixture.Services.CreateScope();
            var session = change.ServiceProvider.GetRequiredService<IDocumentSession>();
            var definition = await session.Query<ContentTypeDefinition>().SingleAsync(d => d.Name == type, Ct);
            definition.Fields.Single(f => f.Name == "Title").Name = "Heading";
            session.Store(definition);

            var entry = (await session.LoadAsync<Content>(CollectionSyncRunner.EntryId(type, "c1"), Ct))!;
            entry.Data["Heading"] = entry.Data["Title"];
            entry.Data.Remove("Title");
            session.Store(entry);
            await session.SaveChangesAsync(Ct);
        }

        var (outcome, _) = await run.WaitAsync(Limit, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Error);
        outcome.Updated.Should().Be(1);
        var stored = (await EntryAsync(type, "c1"))!;
        stored.Data.Should().NotContainKey("Title", "the row was mapped with the type as it is after the rename");
        stored.Data["Heading"].ToString().Should().Be("old");
        stored.Data["Note"].ToString().Should().Be("new note");
    }

    [Fact]
    public async Task A_sync_with_no_field_change_creates_updates_and_leaves_rows_as_before_and_lets_go_of_the_lock()
    {
        var type = await TypeWithEntriesAsync(("d1", "old", "old note"), ("d2", "same", "same note"));
        var fetcher = new FeedFetcher(Feed(("d1", "new", "new note"), ("d3", "fresh", "fresh note"), ("d2", "same", "same note")));

        var (outcome, sync) = await RunAsync(type, fetcher);

        outcome.Succeeded.Should().BeTrue(outcome.Error);
        (outcome.Created, outcome.Updated, outcome.Unchanged, outcome.Skipped).Should().Be((1, 1, 1, 0));
        sync.LastError.Should().BeNull();
        (await EntryAsync(type, "d1"))!.Data["Title"].ToString().Should().Be("new");
        (await EntryAsync(type, "d3"))!.Data["Title"].ToString().Should().Be("fresh");
        (await EntryAsync(type, "d2"))!.Data["Title"].ToString().Should().Be("same");
        (await LocksAsync(type, granted: true)).Should().Be(0, "no row holds the lock once the run ends");
    }

    [Fact]
    public async Task A_change_that_starts_between_two_rows_stops_the_run_after_the_first_and_does_not_archive()
    {
        var type = await TypeWithEntriesAsync(("f1", "old", "old note"), ("f2", "old", "old note"), ("f3", "gone", "gone note"));
        var fetcher = new FeedFetcher(Feed(("f1", "new", "new note"), ("f2", "new", "new note")));

        var (outcome, sync) = await RunAsync(
            type, fetcher,
            configure: s => { s.ArchiveMissing = true; s.SyncedKeys = ["f1", "f2", "f3"]; },
            decorate: inner => new ChangeAfterFirstWrite(inner, () => StoreRunningChangeAsync(type)));

        outcome.Succeeded.Should().BeFalse();
        outcome.Error.Should().Contain("field change running");
        sync.LastError.Should().Contain("field change running");
        (await EntryAsync(type, "f1"))!.Data["Title"].ToString().Should().Be("new", "the row before the change is written");
        (await EntryAsync(type, "f2"))!.Data["Title"].ToString().Should().Be("old", "the row after it is not");
        (await EntryAsync(type, "f3"))!.Status.Should().Be(ContentStatus.Published, "a stopped run does not archive");
        (await LocksAsync(type, granted: true)).Should().Be(0, "the stop lets go of the lock");
    }

    [Fact]
    public async Task A_row_that_is_skipped_lets_go_of_the_lock()
    {
        var type = await TypeWithEntriesAsync(("g1", "old", "old note"));
        var fetcher = new FeedFetcher(Feed(("", "no key", "skipped"), ("g1", "new", "new note")));

        var (outcome, _) = await RunAsync(type, fetcher);

        outcome.Succeeded.Should().BeTrue(outcome.Error);
        (outcome.Updated, outcome.Skipped).Should().Be((1, 1));
        (await LocksAsync(type, granted: true)).Should().Be(0);
    }

    [Fact]
    public async Task A_sync_does_not_wait_for_another_writer_holding_the_lock_shared()
    {
        var type = await TypeWithEntriesAsync(("e1", "old", "old note"));
        var fetcher = new FeedFetcher(Feed(("e1", "new", "new note")));

        using var scope = fixture.Services.CreateScope();
        await FieldChanges.LockTypeSharedAsync(scope.ServiceProvider.GetRequiredService<IDocumentSession>(), type, Ct);
        (await LocksAsync(type, granted: true, "ShareLock")).Should().Be(1, "the other writer holds the lock");

        var (outcome, _) = await Task.Run(() => RunAsync(type, fetcher), Ct).WaitAsync(Limit, Ct);

        outcome.Succeeded.Should().BeTrue(outcome.Error);
        (await EntryAsync(type, "e1"))!.Data["Title"].ToString().Should().Be("new");
    }
}
