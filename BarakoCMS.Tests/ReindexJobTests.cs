using System.Collections.Concurrent;
using System.Net.Http.Json;
using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// A reindex walks a type by cursor in batches that each commit with the cursor, indexes every entry once and none
/// twice, names its tenant in every statement, and can be resumed after a failed batch (#621). The tests call the
/// runner directly, so no queue worker runs beside them.
/// </summary>
[Collection("Integration2")]
public class ReindexJobTests(IntegrationTestFixture factory)
{
    private const int Batch = 50;
    private static readonly string Model = new AiOptions().EmbeddingModel;

    /// <summary>The fake embedder, counting the calls for each text, and failing on a chosen call.</summary>
    private sealed class CountingEmbedder : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private int _calls;

        public ConcurrentDictionary<string, int> PerText { get; } = new();

        /// <summary>The call, counted from one, that throws, or null for none.</summary>
        public int? FailOnCall { get; set; }

        /// <summary>Runs on a call, counted from one, before the backend answers it.</summary>
        public (int Call, Func<Task> Action)? OnCall { get; set; }

        public bool IsConfigured => true;

        public int Calls => _calls;

        public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref _calls);
            if (FailOnCall == call)
            {
                throw new InvalidOperationException("the backend went away");
            }

            if (OnCall is { } hook && hook.Call == call)
            {
                await hook.Action();
            }

            PerText.AddOrUpdate(text, 1, (_, n) => n + 1);
            return await _inner.EmbedAsync(text, ct);
        }
    }

    private static (string Slug, string Body)[] Entries(int count) =>
        Enumerable.Range(0, count).Select(i => ($"e-{i}", $"{Words} n{i}")).ToArray();

    private async Task<(WebApplicationFactory<Program> Host, VectorSearch Search)> ReadyAsync(CapturingMartenLogger? logger = null)
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory, logger);
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        return (host, search);
    }

    private static ReindexContext Context(IDocumentStore store, VectorSearch search, IEmbeddingClient embed, int batch = Batch) =>
        new(store, embed, search, Model, TimeProvider.System, NullLogger.Instance, batch);

    private static async Task<Guid> NewJobAsync(IDocumentStore store, string tenant, params string[] types)
    {
        var now = DateTimeOffset.UtcNow;
        var job = new ReindexJob
        {
            Id = Guid.NewGuid(),
            ContentType = types.Length == 1 ? types[0] : null,
            Types = [.. types],
            Model = Model,
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var session = store.LightweightSession(tenant);
        session.Store(job);
        await session.SaveChangesAsync(Ct);
        return job.Id;
    }

    private static async Task<ReindexJob> LoadJobAsync(IDocumentStore store, string tenant, Guid id)
    {
        await using var session = store.QuerySession(tenant);
        return (await session.LoadAsync<ReindexJob>(id, Ct))!;
    }

    private static Task<long> RowsAsync(string connection, string tenant, string type) =>
        ScalarAsync<long>(connection,
            $"select count(*) from public.barako_ai_embedding_vectors_{Dimensions} where tenant_id = '{tenant}' and content_type = '{type}'");

    private static async Task<int> DocumentsAsync(IDocumentStore store, string tenant, string type)
    {
        await using var session = store.QuerySession(tenant);
        return await session.Query<ContentEmbedding>().CountAsync(e => e.ContentType == type, Ct);
    }

    private static async Task HideAsync(IDocumentStore store, string tenant, Guid id, bool unpublish)
    {
        await using var session = store.LightweightSession(tenant);
        var entry = (await session.LoadAsync<Content>(id, Ct))!;
        if (unpublish)
        {
            entry.Status = ContentStatus.Draft;
        }
        else
        {
            entry.Sensitivity = SensitivityLevel.Sensitive;
        }

        session.Store(entry);
        await session.SaveChangesAsync(Ct);
    }

    private static string NewTenant(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)];

    [Fact]
    public async Task A_reindex_of_more_entries_than_one_batch_indexes_every_entry_once_and_none_twice()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(130));
        var jobId = await NewJobAsync(store, tenant, type);
        var embedder = new CountingEmbedder();
        var cursors = new List<Guid>();

        var more = await ReindexRunner.RunAsync(Context(store, search, embedder), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct,
            async _ => cursors.Add((await LoadJobAsync(store, tenant, jobId)).Cursor));

        more.Should().BeFalse("the job ran to its end");
        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Completed);
        job.Indexed.Should().Be(130);
        job.Skipped.Should().Be(0);
        job.FinishedAt.Should().NotBeNull();
        cursors.Should().HaveCount(3, "130 entries are three batches of at most 50");
        cursors.Select(c => c.ToString("D")).Should().BeInAscendingOrder(StringComparer.Ordinal, "the cursor only moves forward");
        embedder.PerText.Should().HaveCount(130).And.OnlyContain(kv => kv.Value == 1, "no entry was embedded twice");
        (await DocumentsAsync(store, tenant, type)).Should().Be(130);
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(130);
    }

    [Fact]
    public async Task The_quick_route_does_not_say_more_for_a_type_of_exactly_500_entries()
    {
        var (host, _) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, Entries(500));

        var quick = await (await AdminClientAsync(host, factory)).PostAsync($"/api/ai/index/{type}", null, Ct);

        var body = await quick.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        body.GetProperty("indexed").GetInt32().Should().Be(500);
        body.GetProperty("more").GetBoolean().Should().BeFalse("nothing is left after the 500th entry");
    }

    [Fact]
    public async Task A_type_of_more_than_500_entries_is_walked_to_its_end_and_the_quick_route_says_it_left_some()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(520));
        var jobId = await NewJobAsync(store, tenant, type);

        await ReindexRunner.RunAsync(Context(store, search, new CountingEmbedder()), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        (await LoadJobAsync(store, tenant, jobId)).Indexed.Should().Be(520, "the entries past the first 500 are indexed too");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(520);

        var admin = await AdminClientAsync(host, factory);
        var quick = await admin.PostAsync($"/api/ai/index/{type}", null, Ct);
        var body = await quick.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        body.GetProperty("indexed").GetInt32().Should().Be(500);
        body.GetProperty("more").GetBoolean().Should().BeTrue("the quick route stops at 500 and says there are more");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(520, "the quick route replaces rows and adds none");
    }

    [Fact]
    public async Task A_reindex_of_every_type_walks_each_type_and_passes_over_one_that_was_removed()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var first = NewType("ra");
        var second = NewType("rb");
        var gone = NewType("rc");
        await SeedAsync(store, tenant, first, Entries(60));
        await SeedAsync(store, tenant, second, Entries(5));
        var jobId = await NewJobAsync(store, tenant, first, gone, second);

        await ReindexRunner.RunAsync(Context(store, search, new CountingEmbedder()), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Completed);
        job.Indexed.Should().Be(65);
        (await RowsAsync(factory.ConnectionString, tenant, first)).Should().Be(60);
        (await RowsAsync(factory.ConnectionString, tenant, second)).Should().Be(5);
        (await RowsAsync(factory.ConnectionString, tenant, gone)).Should().Be(0);
    }

    [Fact]
    public async Task Every_statement_names_its_tenant_and_another_tenants_rows_are_not_touched()
    {
        var logger = new CapturingMartenLogger();
        var (host, search) = await ReadyAsync(logger);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var a = NewTenant("rx-a");
        var b = NewTenant("rx-b");
        var type = NewType();
        await SeedAsync(store, a, type, Entries(60));
        await SeedAsync(store, b, type, Entries(60));
        var jobId = await NewJobAsync(store, a, type);
        logger.RawCommands.Clear();

        await ReindexRunner.RunAsync(Context(store, search, new CountingEmbedder()), a, jobId, null, TimeSpan.FromMinutes(5), Ct);
        // What the run issued, taken before the checks below: they read as the other tenant on the same store and logger.
        var issued = logger.RawCommands.ToList();

        (await RowsAsync(factory.ConnectionString, a, type)).Should().Be(60);
        (await RowsAsync(factory.ConnectionString, b, type)).Should().Be(0, "the other tenant's entries have the same type name and are not read");
        (await DocumentsAsync(store, b, type)).Should().Be(0);
        string[] tables = ["barako_ai_embedding_vectors_", "mt_doc_content_embeddings", "mt_doc_contents", "mt_doc_ai_reindex_jobs", "mt_doc_contenttypedefinition"];
        var touching = issued.Where(c => tables.Any(t => c.Sql.Contains(t, StringComparison.Ordinal))).ToList();
        touching.Should().NotBeEmpty("the job read and wrote those tables");
        touching.Should().OnlyContain(c => c.Parameters.Any(p => Equals(p.Value, a)), "every statement names the job's tenant as a parameter");
        touching.Should().NotContain(c => c.Parameters.Any(p => Equals(p.Value, b)));
    }

    [Fact]
    public async Task With_enforcement_on_a_reindex_writes_only_its_own_tenants_rows()
    {
        await using var app = await EnforcedDatabaseHost.BuildAsync(
            factory.ConnectionString, Ct,
            modules =>
            {
                modules.Discover = false;
                modules.Add(new AiModule());
            },
            services => services.PostConfigure<AiOptions>(o => o.EmbeddingDimensions = Dimensions));
        var store = app.Services.GetRequiredService<IDocumentStore>();
        await using (var probe = store.Storage.Database.CreateConnection())
        {
            var admin = new NpgsqlConnectionStringBuilder(factory.ConnectionString) { Database = probe.Database }.ConnectionString;
            await ExecuteAsync(admin, "CREATE EXTENSION IF NOT EXISTS vector SCHEMA public");
        }

        var a = await RegisterAsync(store, "rxe-a");
        var b = await RegisterAsync(store, "rxe-b");
        var type = NewType();
        await SeedAsync(store, a, type, Entries(60));
        await SeedAsync(store, b, type, Entries(7));
        var search = await StartAsync(app.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var jobId = await NewJobAsync(store, a, type);

        await ReindexRunner.RunAsync(Context(store, search, new CountingEmbedder()), a, jobId, null, TimeSpan.FromMinutes(5), Ct);

        (await LoadJobAsync(store, a, jobId)).Indexed.Should().Be(60);
        await using var asA = store.QuerySession(a);
        (await asA.AdvancedSql.QueryAsync<long>(
            $"select count(*) from {search.ReadySql!.Table} where content_type = ?", Ct, type)).Single().Should().Be(60);
        await using var asB = store.QuerySession(b);
        (await asB.AdvancedSql.QueryAsync<long>(
            $"select count(*) from {search.ReadySql!.Table} where content_type = ?", Ct, type)).Single().Should().Be(0,
            "the other tenant has no row, and the policy would hide the first tenant's rows from it anyway");
        (await DocumentsAsync(store, b, type)).Should().Be(0);
    }

    private static async Task<string> RegisterAsync(IDocumentStore store, string prefix)
    {
        var slug = NewTenant(prefix);
        await using var session = store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        await session.SaveChangesAsync(Ct);
        return slug;
    }

    [Fact]
    public async Task An_entry_unpublished_or_hidden_while_the_job_runs_is_not_ranked()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        var seeded = await SeedAsync(store, tenant, type, Entries(120));
        var byId = seeded.Select(e => e.Id).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ToList();
        var indexedEarly = byId[0];
        var notReachedYet = byId[^1];
        var jobId = await NewJobAsync(store, tenant, type);

        await ReindexRunner.RunAsync(Context(store, search, new CountingEmbedder()), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct,
            async batch =>
            {
                if (batch == 1)
                {
                    await HideAsync(store, tenant, indexedEarly, unpublish: true);
                    await HideAsync(store, tenant, notReachedYet, unpublish: false);
                }
            });

        var job = await LoadJobAsync(store, tenant, jobId);
        job.Indexed.Should().Be(119, "the entry hidden before its batch was not read, and the first one was already stored");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(119);
        var query = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
        await using var session = store.LightweightSession(tenant);
        var ranked = await VectorQuery.RankAsync(session, search.ReadySql!, type, Model, query, 200, null, Ct);
        ranked.Should().HaveCount(118);
        ranked.Select(h => h.Id).Should().NotContain([indexedEarly, notReachedYet], "neither entry is visible any more");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_entry_unpublished_or_hidden_while_its_batch_is_embedded_gets_no_vector_and_is_counted_as_skipped(bool unpublish)
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        var seeded = await SeedAsync(store, tenant, type, Entries(10));
        var lost = seeded.Select(e => e.Id).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).ElementAt(4);
        var jobId = await NewJobAsync(store, tenant, type);
        var embedder = new CountingEmbedder { OnCall = (3, () => HideAsync(store, tenant, lost, unpublish)) };

        await ReindexRunner.RunAsync(Context(store, search, embedder), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Completed);
        job.Indexed.Should().Be(9);
        job.Skipped.Should().Be(1, "the entry was read as visible and was not visible when the batch was written");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(9, "no vector row was written for it");
        (await DocumentsAsync(store, tenant, type)).Should().Be(9, "and no embedding document");
        await using var session = store.QuerySession(tenant);
        (await session.Query<ContentEmbedding>().AnyAsync(e => e.Id == lost, Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task A_failed_batch_is_resumed_from_the_cursor_and_the_batches_that_committed_are_not_written_again()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(130));
        var jobId = await NewJobAsync(store, tenant, type);
        var failing = new CountingEmbedder { FailOnCall = 60 };

        var first = async () => await ReindexRunner.RunAsync(Context(store, search, failing), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        await first.Should().ThrowAsync<InvalidOperationException>();
        var stopped = await LoadJobAsync(store, tenant, jobId);
        stopped.Indexed.Should().Be(50, "the first batch committed and the second did not");
        stopped.State.Should().Be(ReindexJobState.Running);
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(50);
        var stamps = await StampsAsync(store, tenant, type);
        stamps.Should().HaveCount(50);

        (await ReindexRunner.NoteFailureAsync(Context(store, search, failing), tenant, jobId, ReindexRunner.RetryMessage, 5, Ct))
            .Should().BeFalse("the queue still has attempts left");
        (await LoadJobAsync(store, tenant, jobId)).FailedRuns.Should().Be(1);

        var healthy = new CountingEmbedder();
        await ReindexRunner.RunAsync(Context(store, search, healthy), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        var done = await LoadJobAsync(store, tenant, jobId);
        done.State.Should().Be(ReindexJobState.Completed);
        done.Indexed.Should().Be(130);
        done.FailedRuns.Should().Be(1, "a batch that commits does not clear the count, only a run that queues its successor does");
        healthy.PerText.Should().HaveCount(80, "the resumed run reads only the entries after the cursor");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(130);
        var after = await StampsAsync(store, tenant, type);
        stamps.Should().OnlyContain(kv => after[kv.Key] == kv.Value, "an entry the first run stored was not written again");
    }

    private static async Task<Dictionary<Guid, DateTime>> StampsAsync(IDocumentStore store, string tenant, string type)
    {
        await using var session = store.QuerySession(tenant);
        return (await session.Query<ContentEmbedding>().Where(e => e.ContentType == type).ToListAsync(Ct)).ToDictionary(e => e.Id, e => e.UpdatedAt);
    }

    [Fact]
    public async Task A_job_the_queue_gives_up_on_is_failed_and_what_it_indexed_stays()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(60));
        var jobId = await NewJobAsync(store, tenant, type);
        var context = Context(store, search, new CountingEmbedder());
        await ReindexRunner.RunAsync(context, tenant, jobId, 1, TimeSpan.FromMinutes(5), Ct);

        (await ReindexRunner.NoteFailureAsync(context, tenant, jobId, ReindexRunner.RetryMessage, 2, Ct)).Should().BeFalse();
        (await ReindexRunner.NoteFailureAsync(context, tenant, jobId, ReindexRunner.RetryMessage, 2, Ct)).Should().BeTrue();

        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Failed);
        job.FinishedAt.Should().NotBeNull();
        job.Message.Should().Contain("2 tries");
        job.Indexed.Should().Be(50);
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(50);
    }

    [Fact]
    public async Task A_backend_that_gives_no_vector_for_a_whole_batch_fails_the_run_and_does_not_move_the_cursor()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(10));
        var jobId = await NewJobAsync(store, tenant, type);

        var run = async () => await ReindexRunner.RunAsync(
            Context(store, search, new SilentEmbedder()), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(ReindexRunner.NoVectorsMessage);
        var job = await LoadJobAsync(store, tenant, jobId);
        job.Cursor.Should().Be(Guid.Empty, "nothing was written, so the entries are read again on the next run");
        job.Indexed.Should().Be(0);
        job.Skipped.Should().Be(0);
    }

    private sealed class SilentEmbedder : IEmbeddingClient
    {
        public bool IsConfigured => true;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct) => Task.FromResult<float[]?>(null);
    }

    /// <summary>Answers null for blank text, as the real client does, and counts what it was asked.</summary>
    private sealed class NullForBlankEmbedder : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private int _blank;
        private int _text;

        public bool IsConfigured => true;

        public int BlankCalls => _blank;

        public int TextCalls => _text;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                Interlocked.Increment(ref _blank);
                return Task.FromResult<float[]?>(null);
            }

            Interlocked.Increment(ref _text);
            return _inner.EmbedAsync(text, ct);
        }
    }

    /// <summary>A type whose only field is Sensitive, so its entries have no public text to embed.</summary>
    private static async Task SeedNoPublicTextAsync(IDocumentStore store, string tenant, string type, int count)
    {
        await using var session = store.LightweightSession(tenant);
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = type,
            Fields = [new FieldDefinition { Name = "Secret", DisplayName = "Secret", Type = "string", Sensitivity = SensitivityLevel.Sensitive }],
        });
        for (var i = 0; i < count; i++)
        {
            session.Store(new Content
            {
                Id = Guid.NewGuid(),
                ContentType = type,
                Status = ContentStatus.Published,
                Sensitivity = SensitivityLevel.Public,
                Data = new Dictionary<string, object> { ["Secret"] = $"private {i}" },
            });
        }

        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_type_with_no_public_text_is_skipped_and_the_types_after_it_are_still_indexed()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var blank = NewType("ra");
        var normal = NewType("rb");
        await SeedNoPublicTextAsync(store, tenant, blank, 3);
        await SeedAsync(store, tenant, normal, Entries(5));
        var jobId = await NewJobAsync(store, tenant, blank, normal);
        var embedder = new NullForBlankEmbedder();

        var more = await ReindexRunner.RunAsync(Context(store, search, embedder), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        more.Should().BeFalse();
        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Completed, "entries with nothing to embed are skipped, they do not fail the job");
        job.Skipped.Should().Be(3);
        job.Indexed.Should().Be(5, "the type after the empty one was reached");
        job.Message.Should().BeNull();
        job.FailedRuns.Should().Be(0);
        embedder.BlankCalls.Should().Be(0, "an entry with no text is not sent to the backend");
        embedder.TextCalls.Should().Be(5);
        (await RowsAsync(factory.ConnectionString, tenant, blank)).Should().Be(0);
        (await RowsAsync(factory.ConnectionString, tenant, normal)).Should().Be(5);
    }

    /// <summary>Throws on every <c>every</c>th call, so each run of a job commits a batch and then fails.</summary>
    private sealed class FlakyEmbedder(int every) : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private int _calls;

        public bool IsConfigured => true;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct) =>
            Interlocked.Increment(ref _calls) % every == 0
                ? throw new HttpRequestException("the backend went away")
                : _inner.EmbedAsync(text, ct);
    }

    /// <summary>Cancels a token on its first call and then waits on the cancelled token, as a run past its lease does.</summary>
    private sealed class CancellingEmbedder(CancellationTokenSource lease) : IEmbeddingClient
    {
        public bool IsConfigured => true;

        public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            await lease.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }
    }

    /// <summary>Never answers until it is cancelled.</summary>
    private sealed class HangingEmbedder : IEmbeddingClient
    {
        public bool IsConfigured => true;

        public async Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }
    }

    private static ReindexJobCommandHandler HandlerFor(
        IDocumentStore store, VectorSearch search, IEmbeddingClient embed, params (string Key, string Value)[] settings)
    {
        var scopes = new ServiceCollection().AddSingleton(embed).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build();
        return new ReindexJobCommandHandler(
            scopes, store, configuration, Options.Create(new AiOptions()), search, TimeProvider.System,
            NullLogger<ReindexJobCommandHandler>.Instance);
    }

    [Fact]
    public async Task A_job_whose_runs_each_commit_a_batch_and_then_fail_is_failed_when_the_queue_gives_up()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(300));
        var jobId = await NewJobAsync(store, tenant, type);
        var handler = HandlerFor(store, search, new FlakyEmbedder(Batch + 1));
        var command = new ReindexJobCommand { TenantId = tenant, JobId = jobId };

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var run = async () => await handler.ExecuteAsync(command, Ct);
            await run.Should().ThrowAsync<HttpRequestException>();

            var job = await LoadJobAsync(store, tenant, jobId);
            job.Indexed.Should().Be(attempt * Batch, "each run committed one batch before it failed");
            job.FailedRuns.Should().Be(attempt, "a committed batch does not clear the count the queue is also keeping");
            job.State.Should().Be(attempt < 5 ? ReindexJobState.Running : ReindexJobState.Failed, "the queue gives up on the fifth failure");
        }

        var failed = await LoadJobAsync(store, tenant, jobId);
        failed.Message.Should().Contain("5 tries");
        failed.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_run_cancelled_at_the_lease_is_noted_on_the_job_and_the_cancellation_goes_on_to_the_queue()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(10));
        var jobId = await NewJobAsync(store, tenant, type);
        using var lease = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var handler = HandlerFor(store, search, new CancellingEmbedder(lease));

        var run = async () => await handler.ExecuteAsync(new ReindexJobCommand { TenantId = tenant, JobId = jobId }, lease.Token);

        await run.Should().ThrowAsync<OperationCanceledException>("the queue counts a cancelled run as a failed attempt");
        var job = await LoadJobAsync(store, tenant, jobId);
        job.FailedRuns.Should().Be(1, "the job counts the attempt the queue counted");
        job.Message.Should().Be(ReindexRunner.TimedOutMessage);
        job.Indexed.Should().Be(0);
    }

    [Fact]
    public async Task A_backend_that_hangs_fails_the_batch_within_the_deadline_and_the_job_says_so()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(10));
        var jobId = await NewJobAsync(store, tenant, type);
        var handler = HandlerFor(store, search, new HangingEmbedder(), ("Jobs:LeaseSeconds", "2"));

        var run = async () => await handler.ExecuteAsync(new ReindexJobCommand { TenantId = tenant, JobId = jobId }, Ct);

        await run.Should().ThrowAsync<TimeoutException>("a batch gets half the lease, one second here, and the run is not cancelled");
        var job = await LoadJobAsync(store, tenant, jobId);
        job.FailedRuns.Should().Be(1);
        job.Message.Should().Be(ReindexRunner.TimedOutMessage);
        job.Cursor.Should().Be(Guid.Empty, "nothing was written, so the batch is read again");
    }

    /// <summary>Waits at a barrier on its first call, so two runs that share the barrier have both read their batch before either embeds it.</summary>
    private sealed class GatedEmbedder(Barrier barrier) : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private int _first = 1;

        public bool IsConfigured => true;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref _first, 0) == 1)
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(30), ct);
            }

            return _inner.EmbedAsync(text, ct);
        }
    }

    [Fact]
    public async Task A_run_waits_for_the_jobs_lock_before_it_writes_a_batch()
    {
        var (host, search) = await ReadyAsync();
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(60));
        var jobId = await NewJobAsync(store, tenant, type);
        var held = await HoldAdvisoryLockAsync(factory.ConnectionString, $"ai-reindex:{tenant}:{jobId}");
        Task<bool> run;
        try
        {
            run = Task.Run(() => ReindexRunner.RunAsync(
                Context(store, search, new CountingEmbedder()), tenant, jobId, 1, TimeSpan.FromMinutes(5), Ct), Ct);

            var first = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1), Ct));

            first.Should().NotBeSameAs(run, "the write takes the job's lock, which another connection holds");
            (await LoadJobAsync(store, tenant, jobId)).Cursor.Should().Be(Guid.Empty);
        }
        finally
        {
            await held.DisposeAsync();
        }

        (await run).Should().BeTrue("one batch was run and entries are left");
        var job = await LoadJobAsync(store, tenant, jobId);
        job.Indexed.Should().Be(50);
        job.Cursor.Should().NotBe(Guid.Empty);
    }

    [Fact]
    public async Task Two_runs_of_one_job_at_once_write_each_batch_once()
    {
        var logger = new CapturingMartenLogger();
        var (host, search) = await ReadyAsync(logger);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        var seeded = await SeedAsync(store, tenant, type, Entries(130));
        var jobId = await NewJobAsync(store, tenant, type);
        var first = seeded.Select(e => e.Id).OrderBy(id => id.ToString("D"), StringComparer.Ordinal).First().ToString("D");
        using var barrier = new Barrier(2);
        logger.RawCommands.Clear();

        await Task.WhenAll(
            Task.Run(() => ReindexRunner.RunAsync(Context(store, search, new GatedEmbedder(barrier)), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct), Ct),
            Task.Run(() => ReindexRunner.RunAsync(Context(store, search, new GatedEmbedder(barrier)), tenant, jobId, null, TimeSpan.FromMinutes(5), Ct), Ct));

        var job = await LoadJobAsync(store, tenant, jobId);
        job.State.Should().Be(ReindexJobState.Completed);
        job.Indexed.Should().Be(130, "a batch is counted by the run that wrote it, and only one run writes a batch");
        (await RowsAsync(factory.ConnectionString, tenant, type)).Should().Be(130);
        (await DocumentsAsync(store, tenant, type)).Should().Be(130);
        var writesOfTheFirstEntry = logger.RawCommands.Count(c =>
            c.Sql.StartsWith("INSERT INTO public.barako_ai_embedding_vectors_", StringComparison.Ordinal)
            && c.Parameters.Any(p => Equals(p.Value, first)));
        writesOfTheFirstEntry.Should().Be(1, "both runs read the first batch before either wrote it, and the lock lets one write");
    }

    [Fact]
    public async Task The_409_after_a_model_change_at_the_same_length_clears_once_the_type_is_reindexed()
    {
        await FreshAsync(factory.ConnectionString);
        var original = Host(factory);
        await StartAsync(original.Services);
        var store = original.Services.GetRequiredService<IDocumentStore>();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        await SeedAsync(store, tenant, type, Entries(8));
        (await (await AdminClientAsync(original, factory)).PostAsync($"/api/ai/index/{type}", null, Ct)).EnsureSuccessStatusCode();

        const string other = "another-model-of-the-same-length";
        var changed = Host(factory, null, o => o.EmbeddingModel = other);
        var search = await StartAsync(changed.Services);
        var client = changed.CreateClient();
        var url = $"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}&limit=5";
        (await client.GetAsync(url, Ct)).StatusCode.Should().Be(System.Net.HttpStatusCode.Conflict, "the vectors were made by the old model");

        var jobId = await NewJobAsync(store, tenant, type);
        var context = new ReindexContext(store, new CountingEmbedder(), search, other, TimeProvider.System, NullLogger.Instance, Batch);
        await ReindexRunner.RunAsync(context, tenant, jobId, null, TimeSpan.FromMinutes(5), Ct);

        var after = await client.GetAsync(url, Ct);
        after.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, "every entry now has a vector of the configured model");
        (await after.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct)).GetProperty("results").GetArrayLength().Should().BeGreaterThan(0);
    }
}
