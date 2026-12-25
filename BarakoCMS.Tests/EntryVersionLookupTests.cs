using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// On each route that needs an entry's version, the lookup goes straight to the row in the key.
/// Every test here reads the statements the route sent.
/// </summary>
[Collection("Integration1")]
public class EntryVersionLookupTests
{
    private readonly IntegrationTestFixture _factory;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);
    private WebApplicationFactory<Program>? _host;

    public EntryVersionLookupTests(IntegrationTestFixture factory) => _factory = factory;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new admin's client on the host whose statements are captured.</summary>
    private async Task<HttpClient> AdminAsync()
    {
        var (token, _) = await TestHelpers.CreateAdminUserAsync(_factory);
        _host ??= _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.RemoveStartupNotices()
                .ConfigureMarten(options => options.Logger(_logger))));
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string NewType() => "versionlookup" + Guid.NewGuid().ToString("n")[..10];

    private static async Task<Guid> EntryAsync(HttpClient client, string type)
    {
        var response = await client.PostAsJsonAsync("/api/contents", new
        {
            contentType = type,
            data = new Dictionary<string, object> { ["Title"] = "original" },
        }, Ct);
        response.EnsureSuccessStatusCode();
        var created = await response.Content.ReadFromJsonAsync<barakoCMS.Features.Content.Create.Response>(Ct);
        return created!.Id;
    }

    private static async Task SucceededAsync(HttpResponseMessage response) =>
        response.IsSuccessStatusCode.Should().BeTrue("got {0}: {1}",
            response.StatusCode, await response.Content.ReadAsStringAsync(Ct));

    private void EveryVersionReadGoesStraightToTheRow(Guid id)
    {
        var reads = _logger.Commands
            .Where(c => c.Parameters.Contains(id.ToString()) && IsVersionRead(c.Sql))
            .Select(c => c.Sql)
            .ToList();

        reads.Should().NotBeEmpty("the request reads the entry's version");
        reads.Should().OnlyContain(sql => GoesStraightToTheRow(sql), "the lookup goes straight to the row in the key");
    }

    /// <summary>A select of an entry's mt_version that does not load the entry itself.</summary>
    private static bool IsVersionRead(string sql)
    {
        var from = sql.IndexOf(" from ", StringComparison.OrdinalIgnoreCase);
        if (from < 0 || !sql.StartsWith("select ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var columns = sql[..from];
        return columns.Contains("mt_version", StringComparison.Ordinal)
               && !columns.Contains("data", StringComparison.Ordinal)
               && sql.Contains("mt_doc_contents", StringComparison.Ordinal);
    }

    private static bool GoesStraightToTheRow(string sql)
    {
        var where = sql.IndexOf(" where ", StringComparison.OrdinalIgnoreCase);
        return where >= 0 && sql[where..].Contains("tenant_id = ", StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reading_an_entry_goes_straight_to_the_row_in_the_key()
    {
        var client = await AdminAsync();
        var id = await EntryAsync(client, NewType());
        _logger.Commands.Clear();

        var response = await client.GetAsync($"/api/contents/{id}", Ct);

        await SucceededAsync(response);
        response.Headers.ETag.Should().NotBeNull();
        EveryVersionReadGoesStraightToTheRow(id);
    }

    [Fact]
    public async Task The_version_is_read_through_the_session_with_row_level_security_on()
    {
        await using var app = await EnforcedDatabaseHost.BuildAsync(
            _factory.ConnectionString, Ct, modules => modules.Discover = false);
        var store = app.Services.GetRequiredService<IDocumentStore>();
        var entry = new barakoCMS.Models.Content { Id = Guid.NewGuid(), ContentType = "walled", Data = [] };
        await using var session = store.LightweightSession("walled");
        session.Store(entry);
        await session.SaveChangesAsync(Ct);

        var version = await barakoCMS.Features.Content.ContentUpdateCommit.VersionOfAsync(session, entry, Ct);

        version.Should().NotBeNull("the connection has to carry app.tenant_id, which the session sets");
    }

    [Fact]
    public async Task Saving_an_entry_goes_straight_to_the_row_in_the_key()
    {
        var client = await AdminAsync();
        var id = await EntryAsync(client, NewType());
        var read = await client.GetAsync($"/api/contents/{id}", Ct);
        await SucceededAsync(read);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/contents/{id}")
        {
            Content = JsonContent.Create(new { id, data = new Dictionary<string, object> { ["Title"] = "edited" } }),
        };
        request.Headers.IfMatch.Add(read.Headers.ETag!);
        _logger.Commands.Clear();

        var response = await client.SendAsync(request, Ct);

        await SucceededAsync(response);
        response.Headers.ETag.Should().NotBeNull().And.NotBe(read.Headers.ETag);
        EveryVersionReadGoesStraightToTheRow(id);
    }

    [Fact]
    public async Task Restoring_a_version_goes_straight_to_the_row_in_the_key()
    {
        var client = await AdminAsync();
        var id = await EntryAsync(client, NewType());
        await SucceededAsync(await client.PutAsJsonAsync($"/api/contents/{id}", new
        {
            Id = id,
            Data = new Dictionary<string, object> { ["Title"] = "edited" },
            Version = 1,
        }, Ct));
        var history = await client.GetFromJsonAsync<JsonElement>($"/api/contents/{id}/history", Ct);
        var original = history.GetProperty("items").EnumerateArray()
            .Single(v => v.GetProperty("data").GetProperty("Title").GetString() == "original")
            .GetProperty("versionId").GetGuid();
        _logger.Commands.Clear();

        var response = await client.PostAsJsonAsync($"/api/contents/{id}/rollback/{original}", new { }, Ct);

        await SucceededAsync(response);
        EveryVersionReadGoesStraightToTheRow(id);
    }

    [Fact]
    public async Task A_collection_push_update_goes_straight_to_the_row_in_the_key()
    {
        var client = await AdminAsync();
        var type = NewType();
        var store = _factory.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession();
        session.Store(new ContentTypeDefinition
        {
            Id = Guid.NewGuid(),
            Name = type,
            DisplayName = "Release",
            Fields =
            [
                new FieldDefinition { Name = "slug", Type = "slug", IsRequired = true },
                new FieldDefinition { Name = "title", Type = "string" },
            ],
        });
        await session.SaveChangesAsync(Ct);
        await SucceededAsync(await client.PostAsJsonAsync($"/api/collections/{type}/push",
            new { entries = new[] { new { slug = "a", title = "First" } } }, Ct));
        var id = (await session.Query<barakoCMS.Models.Content>().Where(c => c.ContentType == type).ToListAsync(Ct))
            .Single().Id;
        _logger.Commands.Clear();

        var response = await client.PostAsJsonAsync($"/api/collections/{type}/push",
            new { entries = new[] { new { slug = "a", title = "Second" } } }, Ct);

        await SucceededAsync(response);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("updated").GetInt32().Should().Be(1);
        EveryVersionReadGoesStraightToTheRow(id);
    }

    [Fact]
    public async Task A_status_move_goes_straight_to_the_row_in_the_key()
    {
        var creator = await AdminAsync();
        // Someone else makes the move, as the creator may not submit their own entry.
        var mover = await AdminAsync();
        var type = NewType();
        await SucceededAsync(await creator.PostAsJsonAsync("/api/content-types", new
        {
            name = type,
            displayName = "Invoice",
            fields = new[] { new { name = "Title", type = "string" } },
            lifecycle = new LifecycleDefinition
            {
                States = ["Draft", "Submitted"],
                InitialState = "Draft",
                Transitions = [new StateTransition { Name = "Submit", From = "Draft", To = "Submitted" }],
            },
        }, Ct));
        var id = await EntryAsync(creator, type);
        _logger.Commands.Clear();

        var response = await mover.PutAsJsonAsync($"/api/contents/{id}/status", new { id, transition = "Submit" }, Ct);

        await SucceededAsync(response);
        EveryVersionReadGoesStraightToTheRow(id);
    }
}
