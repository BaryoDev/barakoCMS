using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BarakoCMS.AI;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static BarakoCMS.Tests.VectorTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The reindex routes: who may call them, how a start answers while another job runs, and what the status route
/// tells a tenant (#621). A queue worker may pick up a job these tests start, so none of them waits on one.
/// </summary>
[Collection("IntegrationSerial")]
public class ReindexEndpointTests(IntegrationTestFixture factory)
{
    private static readonly string Model = new AiOptions().EmbeddingModel;

    private async Task<(WebApplicationFactory<Program> Host, IDocumentStore Store, HttpClient Admin)> ReadyHostAsync()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory);
        await StartAsync(host.Services);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        await ClearJobsAsync(store);

        return (host, store, await AdminClientAsync(host, factory));
    }

    /// <summary>
    /// Removes the default tenant's jobs under each job's own lock, the one every run of a job takes before it loads
    /// and stores it. A job an earlier test started can still be run by a live host's queue worker, and that run
    /// stores the job it loaded, so a plain delete that lands between its load and its save is undone by the save and
    /// the next test finds a job it never made. Holding the lock while deleting makes the run wait, and then find none.
    /// </summary>
    private static async Task ClearJobsAsync(IDocumentStore store)
    {
        List<Guid> ids;
        await using (var read = store.QuerySession())
        {
            ids = (await read.Query<ReindexJob>().Select(j => j.Id).ToListAsync(Ct)).ToList();
        }

        foreach (var id in ids)
        {
            await using var session = store.LightweightSession();
            await session.BeginTransactionAsync(Ct);
            await session.QueryAsync<int>(
                "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", Ct, $"ai-reindex:{session.TenantId}:{id}");
            session.Delete<ReindexJob>(id);
            await session.SaveChangesAsync(Ct);
        }
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<Guid> InsertJobAsync(IDocumentStore store, string tenant, string? type, ReindexJobState state, TimeSpan age)
    {
        var at = DateTimeOffset.UtcNow - age;
        var job = new ReindexJob
        {
            Id = Guid.NewGuid(),
            ContentType = type,
            Types = type is null ? [] : [type],
            State = state,
            Model = Model,
            CreatedAt = at,
            UpdatedAt = at,
        };
        await using var session = store.LightweightSession(tenant);
        session.Store(job);
        await session.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<HttpClient> CallerHoldingAsync(WebApplicationFactory<Program> host, params string[] capabilities)
    {
        var unique = $"Reindex Caller {Guid.NewGuid():N}";
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var userId = Guid.NewGuid();
        await using (var session = store.LightweightSession())
        {
            var role = new Role { Id = Guid.NewGuid(), Name = unique, SystemCapabilities = capabilities.ToList() };
            session.Store(role);
            session.Store(new User
            {
                Id = userId,
                Username = $"reindex-{userId:n}",
                Email = $"reindex-{userId:n}@example.com",
                RoleIds = [role.Id],
            });
            await session.SaveChangesAsync(Ct);
        }

        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", factory.CreateToken(roles: [unique], userId: userId.ToString()));
        return client;
    }

    private static HttpRequestMessage Call(string route, string type)
    {
        var path = route.Replace("{type}", type);
        return route.StartsWith("POST", StringComparison.Ordinal)
            ? new HttpRequestMessage(HttpMethod.Post, path[5..]) { Content = Json(new { type }) }
            : new HttpRequestMessage(HttpMethod.Get, path[4..]);
    }

    // ---- who may call ------------------------------------------------------------------------

    [Theory]
    [InlineData("POST /api/ai/reindex")]
    [InlineData("GET /api/ai/reindex/00000000-0000-0000-0000-000000000001")]
    [InlineData("GET /api/ai/index/{type}")]
    public async Task A_caller_who_is_not_signed_in_gets_401(string route)
    {
        var (host, _, _) = await ReadyHostAsync();

        var response = await host.CreateClient().SendAsync(Call(route, "article"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("POST /api/ai/reindex")]
    [InlineData("GET /api/ai/reindex/00000000-0000-0000-0000-000000000001")]
    [InlineData("GET /api/ai/index/{type}")]
    public async Task A_caller_without_manage_search_index_gets_403_and_one_holding_another_capability_too(string route)
    {
        var (host, store, _) = await ReadyHostAsync();
        var nothing = await CallerHoldingAsync(host);
        var other = await CallerHoldingAsync(host, SystemCapabilities.ManageRoles);

        (await nothing.SendAsync(Call(route, "article"), Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await other.SendAsync(Call(route, "article"), Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await using var session = store.QuerySession();
        (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(0, "a refused request starts nothing");
    }

    [Theory]
    [InlineData("POST /api/ai/reindex")]
    [InlineData("GET /api/ai/reindex/00000000-0000-0000-0000-000000000001")]
    [InlineData("GET /api/ai/index/{type}")]
    public async Task A_role_holding_manage_search_index_is_let_in_by_the_capability_alone(string route)
    {
        var (host, _, _) = await ReadyHostAsync();
        var caller = await CallerHoldingAsync(host, AiCapabilities.ManageSearchIndex);

        var response = await caller.SendAsync(Call(route, NewType("none")), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, "the gate let it in and then no such type, or job, was found");
    }

    // ---- starting ----------------------------------------------------------------------------

    [Fact]
    public async Task A_start_answers_202_with_a_link_and_the_job_can_be_read_by_its_own_tenant_only()
    {
        var (host, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words), ("two", Words), ("three", Words));

        var response = await admin.PostAsync("/api/ai/reindex", Json(new { type = type.ToUpperInvariant() }), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = body.GetProperty("id").GetGuid();
        response.Headers.Location!.OriginalString.Should().Be($"/api/ai/reindex/{id}");
        body.GetProperty("contentType").GetString().Should().Be(type, "the stored name, whatever case the request used");
        body.GetProperty("total").GetInt32().Should().Be(3);
        body.GetProperty("joined").GetBoolean().Should().BeFalse();
        body.GetProperty("state").GetString().Should().BeOneOf("Queued", "Running", "Completed");

        var read = await admin.GetAsync(response.Headers.Location, Ct);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await read.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().Be(id);

        var theirs = await InsertJobAsync(store, "other-" + Guid.NewGuid().ToString("n")[..8], null, ReindexJobState.Completed, TimeSpan.Zero);
        (await admin.GetAsync($"/api/ai/reindex/{theirs}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound, "another tenant's job is not found");
        (await admin.GetAsync("/api/ai/reindex/not-a-guid", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_request_for_what_the_running_job_does_joins_it_and_a_request_for_anything_else_is_refused()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        var other = NewType("other");
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        await SeedAsync(store, StorageConstants.DefaultTenantId, other, ("one", Words));
        var running = await InsertJobAsync(store, StorageConstants.DefaultTenantId, type, ReindexJobState.Running, TimeSpan.FromMinutes(1));

        var same = await admin.PostAsync("/api/ai/reindex", Json(new { type = type.ToUpperInvariant() }), Ct);
        var everything = await admin.PostAsync("/api/ai/reindex", Json(new { }), Ct);
        var another = await admin.PostAsync("/api/ai/reindex", Json(new { type = other }), Ct);

        same.StatusCode.Should().Be(HttpStatusCode.OK);
        var joined = await same.Content.ReadFromJsonAsync<JsonElement>(Ct);
        joined.GetProperty("id").GetGuid().Should().Be(running, "the running job is the one answered");
        joined.GetProperty("joined").GetBoolean().Should().BeTrue();
        everything.StatusCode.Should().Be(HttpStatusCode.Conflict);
        another.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await another.Content.ReadAsStringAsync(Ct)).Should().Contain(running.ToString());
        await using var session = store.QuerySession();
        (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(1, "none of the three started a second job");
    }

    [Fact]
    public async Task A_job_that_has_not_moved_for_a_long_time_does_not_hold_the_tenants_place()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        var stale = await InsertJobAsync(store, StorageConstants.DefaultTenantId, type, ReindexJobState.Running, TimeSpan.FromHours(3));

        var response = await admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().NotBe(stale);
        await using var session = store.QuerySession();
        var old = (await session.LoadAsync<ReindexJob>(stale, Ct))!;
        old.State.Should().Be(ReindexJobState.Failed);
        old.Message.Should().Contain("did not move");
    }

    [Fact]
    public async Task A_start_waits_for_the_tenants_start_lock_so_two_requests_cannot_both_start_a_job()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        var held = await HoldAdvisoryLockAsync(factory.ConnectionString, $"ai-reindex-start:{StorageConstants.DefaultTenantId}");
        Task<HttpResponseMessage> post;
        try
        {
            post = admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct);

            var first = await Task.WhenAny(post, Task.Delay(TimeSpan.FromSeconds(1), Ct));

            first.Should().NotBeSameAs(post, "the check for a running job and the start sit behind the tenant's lock");
            await using var session = store.QuerySession();
            (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(0);
        }
        finally
        {
            await held.DisposeAsync();
        }

        (await post).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Two_requests_at_once_while_a_job_runs_both_join_it_and_start_nothing()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        var running = await InsertJobAsync(store, StorageConstants.DefaultTenantId, type, ReindexJobState.Running, TimeSpan.FromMinutes(1));

        var both = await Task.WhenAll(
            admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct),
            admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct));

        both.Select(r => r.StatusCode).Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK);
        foreach (var response in both)
        {
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().Be(running);
        }

        await using var session = store.QuerySession();
        (await session.Query<ReindexJob>().ToListAsync(Ct)).Select(j => j.Id).Should().Equal(running);
    }

    [Fact]
    public async Task A_finished_job_does_not_hold_the_tenants_place()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        var completed = await InsertJobAsync(store, StorageConstants.DefaultTenantId, null, ReindexJobState.Completed, TimeSpan.FromMinutes(1));
        var failed = await InsertJobAsync(store, StorageConstants.DefaultTenantId, null, ReindexJobState.Failed, TimeSpan.FromMinutes(1));

        var response = await admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().NotBe(completed).And.NotBe(failed);
    }

    [Fact]
    public async Task A_job_that_looks_dead_is_marked_failed_only_under_its_own_lock_and_after_reading_it_again()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));
        var stale = await InsertJobAsync(store, StorageConstants.DefaultTenantId, type, ReindexJobState.Running, TimeSpan.FromHours(3));
        var held = await HoldAdvisoryLockAsync(factory.ConnectionString, $"ai-reindex:{StorageConstants.DefaultTenantId}:{stale}");
        Task<HttpResponseMessage> post;
        try
        {
            post = admin.PostAsync("/api/ai/reindex", Json(new { type }), Ct);

            var first = await Task.WhenAny(post, Task.Delay(TimeSpan.FromSeconds(1), Ct));

            first.Should().NotBeSameAs(post, "a run may be writing the job, so the takeover waits for the job's lock");
            await using var session = store.QuerySession();
            (await session.LoadAsync<ReindexJob>(stale, Ct))!.State.Should().Be(ReindexJobState.Running);
            await using var writer = store.LightweightSession();

            // The run that held the lock moved the job on while the request waited.
            writer.Store(new ReindexJob { Id = stale, ContentType = type, Types = [type], State = ReindexJobState.Running, Model = Model, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await writer.SaveChangesAsync(Ct);
        }
        finally
        {
            await held.DisposeAsync();
        }

        var response = await post;

        response.StatusCode.Should().Be(HttpStatusCode.OK, "the job moved while the request waited, so it is alive and the request joins it");
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid().Should().Be(stale);
        await using var after = store.QuerySession();
        (await after.LoadAsync<ReindexJob>(stale, Ct))!.State.Should().Be(ReindexJobState.Running);
    }

    [Fact]
    public async Task A_start_with_no_type_walks_every_type_and_a_bad_request_starts_nothing()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("one", Words));

        var unknown = await admin.PostAsync("/api/ai/reindex", Json(new { type = NewType("missing") }), Ct);
        var tooLong = await admin.PostAsync("/api/ai/reindex", Json(new { type = new string('t', 101) }), Ct);
        var broken = await admin.PostAsync("/api/ai/reindex", new StringContent("{", Encoding.UTF8, "application/json"), Ct);
        var empty = await admin.PostAsync("/api/ai/reindex", Json(new { type = "" }), Ct);
        var blank = await admin.PostAsync("/api/ai/reindex", Json(new { type = "   " }), Ct);

        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        broken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a type that is there and empty is not a request for every type");
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await using (var session = store.QuerySession())
        {
            (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(0);
        }

        var all = await admin.PostAsync("/api/ai/reindex", Json(new { }), Ct);

        all.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var body = await all.Content.ReadFromJsonAsync<JsonElement>(Ct);
        IsNull(body, "contentType").Should().BeTrue("a start for every type names no type");
        await using var after = store.QuerySession();
        var job = (await after.LoadAsync<ReindexJob>(body.GetProperty("id").GetGuid(), Ct))!;
        job.Types.Should().Contain(type, "the job walks every type the tenant has");
    }

    [Fact]
    public async Task A_run_that_queues_its_successor_clears_the_count_of_failed_runs_in_the_same_save()
    {
        var (_, store, _) = await ReadyHostAsync();
        var tenant = StorageConstants.DefaultTenantId;
        var id = await InsertJobAsync(store, tenant, null, ReindexJobState.Running, TimeSpan.FromMinutes(1));
        await using (var session = store.LightweightSession(tenant))
        {
            var job = (await session.LoadAsync<ReindexJob>(id, Ct))!;
            job.FailedRuns = 3;
            session.Store(job);
            await session.SaveChangesAsync(Ct);
        }

        await ReindexRunner.QueueAsync(store, tenant, id, Ct);

        await using var query = store.QuerySession(tenant);
        (await query.LoadAsync<ReindexJob>(id, Ct))!.FailedRuns.Should().Be(0, "the queue counts attempts per run, and this is a new one");
        (await query.Query<JobRecord>().Where(r => r.CommandJson.Contains(id.ToString())).CountAsync(Ct))
            .Should().BeGreaterThan(0, "the successor was queued in the same save");
    }

    [Fact]
    public async Task A_start_with_no_embedding_backend_answers_503_and_says_why()
    {
        var (host, store, _) = await ReadyHostAsync();
        var bare = host.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IEmbeddingClient>(new NoBackend())));
        var admin = await AdminClientAsync(bare, factory);

        var response = await admin.PostAsync("/api/ai/reindex", Json(new { }), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("No embedding backend is configured");
        await using var session = store.QuerySession();
        (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(0, "nothing was started");
    }

    private sealed class CallCounter : IEmbeddingClient
    {
        private readonly FakeEmbeddingClient _inner = new();
        private int _calls;

        public bool IsConfigured => true;

        public int Calls => _calls;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return _inner.EmbedAsync(text, ct);
        }
    }

    private sealed class NoBackend : IEmbeddingClient
    {
        public bool IsConfigured => false;

        public Task<float[]?> EmbedAsync(string text, CancellationToken ct) => Task.FromResult<float[]?>(null);
    }

    [Fact]
    public async Task A_type_name_that_matches_two_stored_types_neither_exactly_answers_400_on_the_start_and_the_status()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var lower = NewType("amb");
        var upper = lower.ToUpperInvariant();
        var mixed = char.ToUpperInvariant(lower[0]) + lower[1..];
        await using var legacy = await LegacyNameIndex.DropAsync(store, async () =>
        {
            await using var cleanup = store.LightweightSession();
            cleanup.DeleteWhere<ContentTypeDefinition>(d => d.Name.ToLower() == lower);
            await cleanup.SaveChangesAsync(CancellationToken.None);
        }, Ct);
        await using (var seed = store.LightweightSession())
        {
            seed.Store(Definition(lower), Definition(upper));
            await seed.SaveChangesAsync(Ct);
        }

        var start = await admin.PostAsync("/api/ai/reindex", Json(new { type = mixed }), Ct);
        var status = await admin.GetAsync($"/api/ai/index/{mixed}", Ct);
        var exact = await admin.GetAsync($"/api/ai/index/{lower}", Ct);

        start.StatusCode.Should().Be(HttpStatusCode.BadRequest, "neither spelling is the one asked for, so it is not a guess");
        status.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        exact.StatusCode.Should().Be(HttpStatusCode.OK, "the exact spelling is stored");
        await using var session = store.QuerySession();
        (await session.Query<ReindexJob>().CountAsync(Ct)).Should().Be(0);
    }

    // ---- status ------------------------------------------------------------------------------

    private static bool IsNull(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    private static async Task<JsonElement> StatusAsync(HttpClient admin, string type)
    {
        var response = await admin.GetAsync($"/api/ai/index/{type}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    [Fact]
    public async Task The_status_counts_the_visible_entries_by_model_and_says_which_changed_and_which_are_missing()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var tenant = StorageConstants.DefaultTenantId;
        var type = NewType();
        var entries = await SeedAsync(store, tenant, type, ("a", Words), ("b", Words), ("c", Words), ("d", Words));
        await using (var back = store.LightweightSession(tenant))
        {
            // An hour back and an hour ahead, so the answer does not depend on how far the database clock is from this one.
            // Content is stored with optimistic concurrency, so it is loaded again for its version and not stored from the seed.
            foreach (var entry in await back.LoadManyAsync<Content>(Ct, entries.Select(e => e.Id).ToArray()))
            {
                entry.UpdatedAt = DateTime.UtcNow.AddHours(-1);
                back.Store(entry);
            }

            await back.SaveChangesAsync(Ct);
        }

        (await admin.PostAsync($"/api/ai/index/{type}", null, Ct)).EnsureSuccessStatusCode();
        await using (var session = store.LightweightSession(tenant))
        {
            var hidden = (await session.LoadAsync<Content>(entries[0].Id, Ct))!;
            hidden.Status = ContentStatus.Draft;
            var edited = (await session.LoadAsync<Content>(entries[1].Id, Ct))!;
            edited.UpdatedAt = DateTime.UtcNow.AddHours(1);
            session.Store(hidden, edited);
            session.Store(Entry(type, "fresh", Words));
            await session.SaveChangesAsync(Ct);
        }

        var status = await StatusAsync(admin, type.ToUpperInvariant());

        status.GetProperty("type").GetString().Should().Be(type);
        status.GetProperty("model").GetString().Should().Be(Model);
        status.GetProperty("dimensions").GetInt32().Should().Be(Dimensions);
        status.GetProperty("ranking").GetString().Should().Be("database");
        status.GetProperty("entries").GetInt32().Should().Be(4, "three that were indexed and still visible, and the new one");
        var indexed = status.GetProperty("indexed");
        indexed.GetArrayLength().Should().Be(1);
        indexed[0].GetProperty("model").GetString().Should().Be(Model);
        indexed[0].GetProperty("entries").GetInt32().Should().Be(3, "the unpublished entry is not counted");
        indexed[0].GetProperty("changedSinceIndexed").GetInt32().Should().Be(1);
        indexed[0].GetProperty("newestIndexedAt").GetDateTimeOffset().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        status.GetProperty("notIndexed").GetInt32().Should().Be(1);
        status.GetProperty("otherModel").GetInt32().Should().Be(0);
        IsNull(status, "job").Should().BeTrue("the tenant never ran a reindex");
    }

    [Fact]
    public async Task Vectors_of_another_model_are_counted_as_other_model_and_the_latest_job_is_shown()
    {
        var (_, store, admin) = await ReadyHostAsync();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("a", Words), ("b", Words));
        (await admin.PostAsync($"/api/ai/index/{type}", null, Ct)).EnsureSuccessStatusCode();
        await ExecuteAsync(factory.ConnectionString,
            $"update public.barako_ai_embedding_vectors_{Dimensions} set model = 'an-older-model' where content_type = '{type}'");
        var job = await InsertJobAsync(store, StorageConstants.DefaultTenantId, null, ReindexJobState.Completed, TimeSpan.FromMinutes(2));

        var status = await StatusAsync(admin, type);

        status.GetProperty("otherModel").GetInt32().Should().Be(2, "a search of the type answers 409 until they are indexed again");
        status.GetProperty("indexed")[0].GetProperty("model").GetString().Should().Be("an-older-model");
        status.GetProperty("job").GetProperty("id").GetGuid().Should().Be(job);
    }

    [Fact]
    public async Task Without_the_table_the_status_counts_the_stored_documents_and_names_no_model()
    {
        await FreshAsync(factory.ConnectionString);
        var host = Host(factory);
        var admin = await AdminClientAsync(host, factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("a", Words), ("b", Words), ("c", Words));
        (await admin.PostAsync($"/api/ai/index/{type}", null, Ct)).EnsureSuccessStatusCode();

        var status = await StatusAsync(admin, type);

        status.GetProperty("ranking").GetString().Should().Be("application", "the start step was not run on this host");
        status.GetProperty("entries").GetInt32().Should().Be(3);
        status.GetProperty("indexed").GetArrayLength().Should().Be(1);
        IsNull(status.GetProperty("indexed")[0], "model").Should().BeTrue("the stored documents carry no model");
        status.GetProperty("indexed")[0].GetProperty("entries").GetInt32().Should().Be(3);
        status.GetProperty("notIndexed").GetInt32().Should().Be(0);
        status.GetProperty("otherModel").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task A_model_whose_vectors_are_not_as_long_as_the_table_is_ranked_in_the_application_and_the_status_says_so()
    {
        const int tableLength = 64;
        await FreshAsync(factory.ConnectionString);
        var embedder = new CallCounter();
        var host = Host(factory, null, o => o.EmbeddingDimensions = tableLength)
            .WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IEmbeddingClient>(embedder)));
        var search = await StartAsync(host.Services);
        search.State.Should().Be(VectorSearchState.Ready);
        var admin = await AdminClientAsync(host, factory);
        var store = host.Services.GetRequiredService<IDocumentStore>();
        var type = NewType();
        await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("a", Words), ("b", Words), ("c", Words));
        (await admin.PostAsync($"/api/ai/index/{type}", null, Ct)).EnsureSuccessStatusCode();
        var callsToIndex = embedder.Calls;
        callsToIndex.Should().BeGreaterThan(0, "indexing is what calls the backend");

        var status = await StatusAsync(admin, type);
        await StatusAsync(admin, type);

        embedder.Calls.Should().Be(callsToIndex, "the status route makes no call to the embedding backend");
        status.GetProperty("dimensions").GetInt32().Should().Be(tableLength);
        status.GetProperty("ranking").GetString().Should().Be("application", "the fake model makes 128 long vectors and the table holds 64, so search ranks the documents");
        status.GetProperty("entries").GetInt32().Should().Be(3);
        status.GetProperty("indexed").GetArrayLength().Should().Be(1);
        status.GetProperty("indexed")[0].GetProperty("entries").GetInt32().Should().Be(3, "the stored documents are what search ranks");
        IsNull(status.GetProperty("indexed")[0], "model").Should().BeTrue();
        status.GetProperty("notIndexed").GetInt32().Should().Be(0);
        var ranked = await host.CreateClient().GetAsync($"/api/public/{type}/semantic?q={Uri.EscapeDataString(Words)}&limit=5", Ct);
        ranked.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ranked.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("results").GetArrayLength().Should().Be(3, "search ranks them in the application, as the status says");
    }

    [Fact]
    public async Task The_status_tells_only_what_the_callers_tenant_holds()
    {
        var (host, store, admin) = await ReadyHostAsync();
        var search = host.Services.GetRequiredService<VectorSearch>();
        var type = NewType();
        var mine = await SeedAsync(store, StorageConstants.DefaultTenantId, type, ("a", Words), ("b", Words));
        var theirTenant = "st-b-" + Guid.NewGuid().ToString("n")[..8];
        var theirs = await SeedAsync(store, theirTenant, type, Enumerable.Range(0, 6).Select(i => ($"t-{i}", Words)).ToArray());
        var vector = (await new FakeEmbeddingClient().EmbedAsync(Words, Ct))!;
        foreach (var (tenant, list) in new[] { (StorageConstants.DefaultTenantId, mine), (theirTenant, theirs) })
        {
            await using var session = store.LightweightSession(tenant);
            foreach (var entry in list)
            {
                session.Store(new ContentEmbedding { Id = entry.Id, ContentType = type, Title = "x", Vector = vector });
                VectorQuery.QueueWrite(session, search.ReadySql!, entry.Id, type, Model, vector);
            }

            await session.SaveChangesAsync(Ct);
        }

        await InsertJobAsync(store, theirTenant, null, ReindexJobState.Completed, TimeSpan.Zero);

        var status = await StatusAsync(admin, type);

        status.GetProperty("entries").GetInt32().Should().Be(2);
        status.GetProperty("indexed")[0].GetProperty("entries").GetInt32().Should().Be(2, "the other tenant's six rows are not counted");
        IsNull(status, "job").Should().BeTrue("the other tenant's job is not shown");
    }
}
