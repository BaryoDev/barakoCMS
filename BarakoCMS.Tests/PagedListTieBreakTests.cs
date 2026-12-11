using System.Net;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using barakoCMS.Models;
using FluentAssertions;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A paged admin list that sorts on a column rows can share must still show every row once across
/// its pages.
/// </summary>
/// <remarks>
/// Every row in each test carries the same sort value, so the sort alone leaves their order to the
/// database, and it may differ from one page read to the next. The id is the last key, so the pages
/// read end to end are the rows in id order. Each test runs in a tenant of its own, so the list
/// holds only the rows the test saved. Fourteen rows at three a page fill five pages.
/// </remarks>
[Collection("Integration2")]
public class PagedListTieBreakTests(IntegrationTestFixture factory)
{
    private const int Rows = 14;
    private const int PageSize = 3;
    private const int MaxReads = 10;

    private readonly ConfigCallers _callers = new(factory);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_connector_list_shows_every_connector_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new Connector
        {
            Id = id, Name = "Same name", Slug = $"c-{id:n}", BaseUrl = "https://example.net",
        });

        await AssertEveryRowOnceAsync(client, "/api/connectors", saved);
    }

    [Fact]
    public async Task The_query_list_shows_every_query_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new QueryDefinition
        {
            Id = id, Name = "Same name", Slug = $"q-{id:n}", ContentType = "Subscriber",
        });

        await AssertEveryRowOnceAsync(client, "/api/queries", saved);
    }

    [Fact]
    public async Task The_request_list_shows_every_request_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new RequestDefinition
        {
            Id = id, Name = "Same name", Slug = $"r-{id:n}", ConnectorSlug = "any",
        });

        await AssertEveryRowOnceAsync(client, "/api/requests", saved);
    }

    [Fact]
    public async Task The_workflow_list_shows_every_workflow_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new WorkflowDefinition
        {
            Id = id, Name = "Same name", TriggerContentType = "Subscriber", TriggerEvent = "Created",
        });

        await AssertEveryRowOnceAsync(client, "/api/workflows", saved);
    }

    [Fact]
    public async Task The_user_group_list_shows_every_group_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new UserGroup { Id = id, Name = "Same name" });

        await AssertEveryRowOnceAsync(client, "/api/user-groups", saved);
    }

    [Fact]
    public async Task The_collection_sync_list_shows_every_sync_with_one_name_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var saved = await SaveAsync(tenant, id => new CollectionSync
        {
            Id = id, Name = "Same name", Slug = $"s-{id:n}", ContentType = "Download",
        });

        await AssertEveryRowOnceAsync(client, "/api/collection-syncs", saved);
    }

    [Fact]
    public async Task The_job_list_shows_every_job_with_one_creation_time_once()
    {
        var (tenant, client) = await TenantClientAsync();
        var created = DateTime.UtcNow.AddMinutes(-5);

        // Pending, a year ahead and expiring after that. The claim (MartenJobStorageProvider.GetNextBatchAsync)
        // matches pending jobs by the queue's own predicate, and no command is registered under
        // "tie-break", so nothing polls it. The purge (PurgeStaleJobsAsync) acts only on jobs the
        // stale predicate matches, which needs an expiry that has passed.
        var saved = await SaveAsync(tenant, id => new JobRecord
        {
            TrackingID = id,
            TenantId = tenant,
            QueueID = "tie-break",
            CommandType = "tie-break",
            CommandJson = "{}",
            CreatedAt = created,
            ExecuteAfter = created.AddDays(365),
            ExpireOn = created.AddDays(366),
            DequeueAfter = created.AddDays(365),
            MaxAttempts = 5,
            State = JobState.Pending,
        });

        await AssertEveryRowOnceAsync(client, "/api/jobs", saved);
    }

    private async Task<(string Tenant, HttpClient Client)> TenantClientAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    /// <summary>Stores <see cref="Rows"/> documents in the tenant, each with a random id, and returns the ids.</summary>
    private async Task<List<Guid>> SaveAsync<T>(string tenant, Func<Guid, T> make)
        where T : notnull
    {
        var ids = Enumerable.Range(0, Rows).Select(_ => Guid.NewGuid()).ToList();
        await _callers.StoreInTenantAsync(tenant, ids.Select(id => (object)make(id)).ToArray());
        return ids;
    }

    private static async Task AssertEveryRowOnceAsync(HttpClient client, string route, List<Guid> saved)
    {
        saved.Should().HaveCount(Rows);

        var read = new List<Guid>();
        var total = 0;
        for (var page = 1; page <= MaxReads; page++)
        {
            var res = await client.GetAsync($"{route}?page={page}&pageSize={PageSize}", Ct);
            var body = await res.Content.ReadAsStringAsync(Ct);
            res.StatusCode.Should().Be(HttpStatusCode.OK, body);

            var root = JsonDocument.Parse(body).RootElement;
            total = root.GetProperty("totalItems").GetInt32();
            var items = root.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()).ToList();
            if (items.Count == 0)
            {
                break;
            }

            read.AddRange(items);
        }

        total.Should().Be(Rows, "the tenant holds only the rows this test saved");
        read.Should().HaveCount(Rows, "four pages of three, one of two, and nothing past them");
        read.Should().OnlyHaveUniqueItems("a row on two pages means another was skipped");
        read.Should().BeEquivalentTo(saved);
        read.Should().Equal(saved.OrderBy(id => id), "rows with one sort value come in id order");
    }
}
