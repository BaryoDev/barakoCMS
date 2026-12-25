using System.Collections;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Search;
using barakoCMS.Data;
using barakoCMS.Events;
using barakoCMS.Extensions;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Lists = BarakoCMS.Tests.PublicListColumnsTests;
using Search = BarakoCMS.Tests.SearchSignaturesSchemaTests;

namespace BarakoCMS.Tests;

/// <summary>Saving an entry writes its search signature, once a start has found the search tables.</summary>
[Collection("Integration1")]
public class SearchSignaturesListenerTests
{
    private const string Type = "post";
    private const string Other = "acme";
    private const string Home = JasperFx.StorageConstants.DefaultTenantId;

    private const string Forget =
        "update public.barako_search_sigs set sig = null, sig_md5 = null, sig_version = null";

    private const string Signed =
        "select count(*)::text from public.barako_search_sigs where sig_version is not null";

    private const string Stale =
        "select count(*)::text from public.barako_search_sigs "
        + "where sig_version is not null and sig_md5 is distinct from text_md5";

    private readonly IntegrationTestFixture _factory;

    public SearchSignaturesListenerTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The tenant import writes its rows this way.</summary>
    [Fact]
    public async Task Rows_inserted_without_a_store_are_listed_in_PendingChanges()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        await using var session = host.Store.LightweightSession(Home);
        var entry = Search.Entry("inserted");

        session.InsertObjects(new object[] { entry });

        session.PendingChanges.InsertsFor<Content>().Should().ContainSingle().Which.Should().BeSameAs(entry);
    }

    [Fact]
    public async Task A_before_save_listener_can_queue_a_write_that_runs_after_the_document()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        var entry = Search.Entry("stored by the document write");
        await using var session = host.Store.LightweightSession(Home);
        session.Listeners.Add(new Queued(
            "update public.mt_doc_contents set data = jsonb_set(data, '{SearchText}', '\"set by the queued write\"') "
            + "where id = ?", entry.Id));

        session.Store(entry);
        await session.SaveChangesAsync(Ct);

        (await TextAsync(admin, entry.Id)).Should().Be("set by the queued write");
    }

    /// <summary>
    /// Every signature is cleared before each write, so what is there after it was written by that save.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_write_path_leaves_a_current_signature(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        var entries = await ReadyAsync(host);

        await AssertSessionWritesAsync(host.Store, admin, entries);
        var written = await AssertWriterAsync(host, admin);
        await AssertBackfillAsync(host.Store, admin, entries[3].Id);
        await AssertFieldActionAsync(host.Store, admin, entries[0].Id);
        await AssertFieldActionAsync(host.Store, admin, written);
        await AssertRebuildAsync(host, admin, written);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_write_for_another_tenant_leaves_no_row_under_the_session_tenant(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        await ReadyAsync(host);
        var mine = Search.Entry("words of the default tenant");
        await Search.SaveAsync(host.Store, Home, mine);
        var theirs = Search.Entry("words of the other tenant");
        theirs.Id = mine.Id;

        await using var session = host.Store.LightweightSession(Home);
        session.ForTenant(Other).Store(theirs);
        var failure = await Record.ExceptionAsync(() => session.SaveChangesAsync(Ct));

        await AssertSignedAsync(admin, "a write for another tenant", Home, mine.Id);
        (await Search.ScalarAsync(admin, Stale)).Should().Be("0");
        (await Search.ScalarAsync(admin,
            "select count(*)::text from public.barako_search_sigs s where not exists (select 1 from "
            + "public.mt_doc_contents c where c.tenant_id = s.tenant_id and c.id = s.id)")).Should().Be("0");
        if (!walled)
        {
            failure.Should().BeNull();
            (await Search.ScalarAsync(admin,
                $"select count(*)::text from public.barako_search_sigs where id = '{mine.Id}' "
                + $"and tenant_id = '{Other}' and sig_version is null"))
                .Should().Be("1", "the listener names the session's tenant, so this row waits for the command");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_signature_and_the_entry_commit_together_or_not_at_all(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        var entries = await ReadyAsync(host);

        // Only the listener and the command set sig, so this refuses the listener's write and nothing else.
        await Search.ExecuteAsync(admin,
            "create function public.refuse_signature() returns trigger language plpgsql as "
            + "$$ begin raise exception 'signature refused'; end $$; "
            + "create trigger refuse_signature before update of sig on public.barako_search_sigs "
            + "for each row execute function public.refuse_signature()");
        var refused = Search.Entry("never kept");

        await FluentActions.Awaiting(() => Search.SaveAsync(host.Store, Home, refused)).Should().ThrowAsync<Exception>();
        await FluentActions.Awaiting(() => Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "nor this"))
            .Should().ThrowAsync<Exception>();

        (await Search.ScalarAsync(admin,
            $"select count(*)::text from public.mt_doc_contents where id = '{refused.Id}'")).Should().Be("0");
        (await TextAsync(admin, entries[0].Id)).Should().Be("hello world");
        await Search.ExecuteAsync(admin, "drop trigger refuse_signature on public.barako_search_sigs");

        // The other way round: the save fails after the signature was written.
        await using (var session = host.Store.LightweightSession(Home))
        {
            var entry = (await session.LoadAsync<Content>(entries[0].Id, Ct))!;
            entry.SearchText = "rolled back";
            session.Store(entry);
            session.Listeners.Add(new Queued("update public.no_such_table set nothing = 1"));
            await FluentActions.Awaiting(() => session.SaveChangesAsync(Ct)).Should().ThrowAsync<Exception>();
        }

        (await TextAsync(admin, entries[0].Id)).Should().Be("hello world");
        await AssertSignedAsync(admin, "a save that failed", Home, entries[0].Id);
    }

    [Fact]
    public async Task A_save_of_the_same_text_does_not_rewrite_the_signature_row()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        var entries = await ReadyAsync(host);
        var version = "select ctid::text || ' ' || xmin::text from public.barako_search_sigs "
            + $"where id = '{entries[0].Id}'";
        var before = await Search.ScalarAsync(admin, version);

        await Lists.EditAsync(host.Store, entries[0].Id, c => c.Data["Title"] = "renamed");

        (await Search.ScalarAsync(admin, version)).Should().Be(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_database_without_the_command_writes_as_before(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        var entries = await Search.SeedAsync(host.Store);

        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "edited");
        await using (var session = host.Store.LightweightSession(Home))
        {
            session.Delete<Content>(entries[1].Id);
            await session.SaveChangesAsync(Ct);
        }

        SearchSignatures.IsReady(host.Store).Should().BeFalse();
        (await TextAsync(admin, entries[0].Id)).Should().Be("edited");
        (await Search.ScalarAsync(admin, "select coalesce(to_regclass('public.barako_search_sigs')::text, 'none')"))
            .Should().Be("none");
    }

    [Fact]
    public async Task An_app_that_has_not_started_since_the_command_signs_nothing()
    {
        await using var host = await Lists.HostAsync(_factory, walled: false);
        var admin = Search.AdminOf(_factory, host);
        var entries = await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await Search.ExecuteAsync(admin, Forget);

        await Search.SaveAsync(host.Store, Home, Search.Entry("saved before the restart"));
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "edited before the restart");

        (await Search.ScalarAsync(admin, Signed)).Should().Be("0");

        await host.App.ApplyMartenSchemaAsync();
        await Lists.EditAsync(host.Store, entries[0].Id, c => c.SearchText = "edited after the restart");

        (await Search.ScalarAsync(admin, Signed)).Should().Be("1");
        await AssertSignedAsync(admin, "the restart", Home, entries[0].Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saves_and_truncate_beside_searches_do_not_deadlock(bool walled)
    {
        await using var host = await Lists.HostAsync(_factory, walled);
        var admin = Search.AdminOf(_factory, host);
        await ReadyAsync(host);
        var entries = Enumerable.Range(0, 20).Select(i => Search.Entry($"start {i}")).ToArray();
        await Search.SaveAsync(host.Store, Home, entries);
        var ids = entries.Select(e => e.Id).Order().ToArray();

        var writers = Enumerable.Range(0, 4).Select(writer => WriteAsync(host.Store, ids, writer));
        await Task.WhenAll([.. writers, ReadAsync(admin), TruncateAsync(admin)]);

        (await Search.ScalarAsync(admin, Stale)).Should().Be("0");
        (await DeadlocksAsync(admin)).Should().Be("0");
    }

    private static async Task<List<Content>> ReadyAsync(Lists.Host host)
    {
        var entries = await Search.SeedAsync(host.Store);
        (await Search.CommandAsync(host)).Code.Should().Be(0);
        await host.App.ApplyMartenSchemaAsync();
        SearchSignatures.IsReady(host.Store).Should().BeTrue();
        return entries;
    }

    /// <summary>A store, an edit, the insert the tenant import uses, a dirty tracked change and a delete.</summary>
    private static async Task AssertSessionWritesAsync(IDocumentStore store, string admin, List<Content> entries)
    {
        await Search.ExecuteAsync(admin, Forget);
        var created = Search.Entry("brand new words");
        var empty = Search.Entry(null);
        await Search.SaveAsync(store, Home, created, empty);
        await AssertSignedAsync(admin, "a create", Home, created.Id, empty.Id);

        await Search.ExecuteAsync(admin, Forget);
        await using (var session = store.LightweightSession(Other))
        {
            var theirs = (await session.LoadAsync<Content>(entries[2].Id, Ct))!;
            theirs.SearchText = "changed in the other tenant";
            session.Store(theirs);
            await session.SaveChangesAsync(Ct);
        }

        await AssertSignedAsync(admin, "an update in another tenant", Other, entries[2].Id);

        await Search.ExecuteAsync(admin, Forget);
        var imported = Search.Entry("imported words");
        await using (var session = store.LightweightSession(Other))
        {
            session.InsertObjects(new object[] { imported });
            await session.SaveChangesAsync(Ct);
        }

        await AssertSignedAsync(admin, "an insert", Other, imported.Id);

        await Search.ExecuteAsync(admin, Forget);
        await using (var session = store.DirtyTrackedSession(Home))
        {
            var tracked = (await session.LoadAsync<Content>(entries[1].Id, Ct))!;
            tracked.SearchText = "changed without a store";
            await session.SaveChangesAsync(Ct);
        }

        await AssertSignedAsync(admin, "a tracked change", Home, entries[1].Id);

        await using (var session = store.LightweightSession(Home))
        {
            session.Delete<Content>(created.Id);
            await session.SaveChangesAsync(Ct);
        }

        (await Search.ScalarAsync(admin,
            $"select count(*)::text from public.barako_search_sigs where id = '{created.Id}'")).Should().Be("0");
    }

    /// <summary>Create, edit and publish through the writer, which collection sync writes through too.</summary>
    private static async Task<Guid> AssertWriterAsync(Lists.Host host, string admin)
    {
        var id = Guid.NewGuid();
        var author = Guid.NewGuid();
        var data = new Dictionary<string, object> { ["Title"] = "written", ["Slug"] = "written-by-the-writer" };

        await Search.ExecuteAsync(admin, Forget);
        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IContentWriter>().CreateAsync(
                new ContentCreated(id, Type, data, ContentStatus.Draft, author, "written first",
                    SensitivityLevel.Hidden, DateTime.UtcNow), Ct);
            await scope.ServiceProvider.GetRequiredService<IDocumentSession>().SaveChangesAsync(Ct);
        }

        await AssertSignedAsync(admin, "a hidden draft from the writer", Home, id);

        await AppendAsync(host, admin, id, new ContentUpdated(id, data, author, "written second", DateTime.UtcNow));
        await AppendAsync(host, admin, id,
            new ContentStatusChanged(id, ContentStatus.Published, author, DateTime.UtcNow));
        return id;
    }

    private static async Task AppendAsync(Lists.Host host, string admin, Guid id, object change)
    {
        await Search.ExecuteAsync(admin, Forget);
        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            var content = (await session.LoadAsync<Content>(id, Ct))!;
            await scope.ServiceProvider.GetRequiredService<IContentWriter>().AppendAsync(content, change, Ct);
            await session.SaveChangesAsync(Ct);
        }

        await AssertSignedAsync(admin, change.GetType().Name, Home, id);
    }

    private static async Task AssertBackfillAsync(IDocumentStore store, string admin, Guid withoutText)
    {
        await Search.ExecuteAsync(admin, Forget);
        await using (var session = store.LightweightSession(Home))
        {
            await DataSeeder.BackfillSearchTextAsync(session, Ct);
        }

        (await TextAsync(admin, withoutText)).Should().Contain("hello");
        await AssertSignedAsync(admin, "the search text backfill", Home, withoutText);
    }

    /// <summary>One entry with no stream and one with a stream take different paths in the action.</summary>
    private static async Task AssertFieldActionAsync(IDocumentStore store, string admin, Guid id)
    {
        await Search.ExecuteAsync(admin, Forget);
        await using (var session = store.LightweightSession(Home))
        {
            var writer = new ContentWriter(session, new ContentSourcingPolicyService(session),
                new ConfigurationBuilder().Build());
            var action = new UpdateFieldAction(session, writer, new ContentLifecycleRunner([], session),
                NullLogger<UpdateFieldAction>.Instance);
            var result = await action.RunAsync(
                new Dictionary<string, string> { ["Field"] = "data.Title", ["Value"] = "set by a workflow" },
                new Content { Id = id, LastModifiedBy = Guid.NewGuid() }, Ct);
            result.Succeeded.Should().BeTrue(result.Error ?? "the action succeeds");
        }

        await AssertSignedAsync(admin, "a workflow field update", Home, id);
    }

    private static async Task AssertRebuildAsync(Lists.Host host, string admin, Guid id)
    {
        await using (var session = host.Store.LightweightSession(Home))
        {
            session.Store(new ContentTypeSourcingPolicy { Name = Type, EventSourced = true });
            session.Delete<Content>(id);
            await session.SaveChangesAsync(Ct);
        }

        await using (var scope = host.App.Services.CreateAsyncScope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<IContentRebuilder>().RebuildAsync(Type, Ct);
            result.Rebuilt.Should().BePositive();
        }

        await AssertSignedAsync(admin, "a rebuild", Home, id);
    }

    /// <summary>Each entry's row, in its tenant, holds what the command would write for its stored text.</summary>
    private static async Task AssertSignedAsync(string admin, string after, string tenant, params Guid[] ids)
    {
        await using var connection = new NpgsqlConnection(admin);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select c.data ->> 'SearchText', s.sig_md5, s.sig_version, s.sig from public.mt_doc_contents c "
            + "join public.barako_search_sigs s on s.tenant_id = c.tenant_id and s.id = c.id "
            + "where c.tenant_id = @tenant and c.id = any(@ids)", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        command.Parameters.AddWithValue("ids", ids);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = 0;
        while (await reader.ReadAsync(Ct))
        {
            rows++;
            var text = reader.IsDBNull(0) ? null : reader.GetString(0);
            reader.IsDBNull(2).Should().BeFalse($"'{text}' is signed after {after}");
            reader.GetInt16(2).Should().Be(SearchSignature.Version);
            (reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1))
                .Should().Be(text is null ? null : (Guid?)SearchSignature.TextMd5(text), after);
            reader.GetFieldValue<BitArray>(3).Cast<bool>()
                .SequenceEqual(SearchSignature.Sign(text).Cast<bool>()).Should().BeTrue($"the bits follow {after}");
        }

        rows.Should().Be(ids.Length, after);
    }

    private static Task<string> TextAsync(string admin, Guid id) =>
        Search.ScalarAsync(admin, $"select data ->> 'SearchText' from public.mt_doc_contents where id = '{id}'");

    /// <summary>Every writer takes the entries in id order, so only the side rows could cross them.</summary>
    private static async Task WriteAsync(IDocumentStore store, Guid[] ids, int writer)
    {
        for (var round = 0; round < 15; round++)
        {
            await using var session = store.LightweightSession(Home);
            var loaded = await session.LoadManyAsync<Content>(Ct, ids);
            foreach (var entry in loaded.OrderBy(c => c.Id))
            {
                entry.SearchText = $"writer {writer} round {round}";
                session.Store(entry);
            }

            session.Store(Search.Entry($"new from writer {writer} round {round}"));
            try
            {
                await session.SaveChangesAsync(Ct);
            }
            catch (Exception lost) when (LostTheRace(lost))
            {
                // Another writer or the truncate got there first.
            }
        }
    }

    private static bool LostTheRace(Exception error) =>
        error is JasperFx.ConcurrencyException
        || (error is AggregateException many && many.InnerExceptions.All(LostTheRace));

    /// <summary>Entries first, then the side rows, the order a search joins them in.</summary>
    private static async Task ReadAsync(string admin)
    {
        for (var i = 0; i < 100; i++)
        {
            await Search.ScalarAsync(admin,
                "select count(*)::text from public.mt_doc_contents c join public.barako_search_sigs s "
                + "on s.tenant_id = c.tenant_id and s.id = c.id");
        }
    }

    private static async Task TruncateAsync(string admin)
    {
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(40), Ct);
            await Search.ExecuteAsync(admin, "truncate public.mt_doc_contents");
        }
    }

    /// <summary>
    /// Marten retries a save that deadlocked, so only the server's count shows one. A backend hands its
    /// counts over by the time it has exited, so the others are ended first.
    /// </summary>
    private static async Task<string> DeadlocksAsync(string admin)
    {
        var alone = new NpgsqlConnectionStringBuilder(admin) { Pooling = false }.ConnectionString;
        await Search.ExecuteAsync(alone,
            "select pg_terminate_backend(pid, 5000) from pg_stat_activity "
            + "where datname = current_database() and pid <> pg_backend_pid()");
        return await Search.ScalarAsync(alone,
            "select deadlocks::text from pg_stat_database where datname = current_database()");
    }

    private sealed class Queued(string sql, params object[] values) : DocumentSessionListenerBase
    {
        public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
        {
            session.QueueSqlCommand(sql, values);
            return Task.CompletedTask;
        }
    }
}
