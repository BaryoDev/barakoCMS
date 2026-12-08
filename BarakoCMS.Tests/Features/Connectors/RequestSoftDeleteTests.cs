using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using barakoCMS.Features.Connectors;
using barakoCMS.Features.Requests;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// Deleting a request definition keeps it through a restore window. Restore brings it back, erase
/// removes it, and nothing runs it while it is deleted (#625).
/// </summary>
/// <remarks>
/// Most tests run in a tenant of their own, so a list holds only what the test made. Every
/// assertion about what is gone first asserts that the thing existed.
/// </remarks>
[Collection("Integration1")]
public class RequestSoftDeleteTests
{
    private readonly IntegrationTestFixture _factory;
    private readonly ConfigCallers _callers;

    public RequestSoftDeleteTests(IntegrationTestFixture factory)
    {
        _factory = factory;
        _callers = new ConfigCallers(factory);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _factory.Services.GetRequiredService<IDocumentStore>();

    [Fact]
    public async Task Deleting_keeps_the_request_and_restore_brings_back_a_working_one()
    {
        var client = await _factory.CreateClientAsync("SuperAdmin");
        var subject = await RequestKit.SeedAsync(
            _factory, [new FieldDefinition { Name = "Title", DisplayName = "Title", Type = "string" }],
            new() { ["Title"] = "hello there" });
        var slug = Names.Slug();
        (await client.PostAsJsonAsync("/api/requests", RequestBody(slug, subject.ConnectorSlug), Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var before = await DryRunAsync(client, slug, subject.EntryId);
        before.GetProperty("wouldSend").GetBoolean().Should().BeTrue("the control: the live request composes");

        (await client.DeleteAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        using (var scope = _factory.Services.CreateScope())
        {
            var kept = await scope.ServiceProvider.GetRequiredService<IQuerySession>()
                .Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug, Ct);
            kept.Should().NotBeNull("a delete marks the request, it does not remove it");
            kept!.DeletedAt.Should().NotBeNull();
        }

        (await client.GetAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/requests/{slug}/dry-run/{subject.EntryId}", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var restored = await client.PostAsync($"/api/requests/{slug}/restore", null, Ct);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await restored.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("slug").GetString().Should().Be(slug);

        var after = await DryRunAsync(client, slug, subject.EntryId);
        after.GetProperty("wouldSend").GetBoolean().Should().BeTrue("the restored request composes again");
        after.GetProperty("body").GetString().Should().Contain("hello there");
    }

    [Fact]
    public async Task A_deleted_request_is_gone_from_the_list_and_every_route_that_takes_its_slug_and_the_deleted_list_holds_it()
    {
        var (_, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);

        (await ListSlugsAsync(client, "/api/requests")).Should().Contain(slug, "the control: it is listed while live");
        (await client.GetAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.DeleteAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await ListSlugsAsync(client, "/api/requests")).Should().NotContain(slug);
        (await client.GetAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var deleted = await client.GetFromJsonAsync<JsonElement>("/api/requests?deleted=true&pageSize=100", Ct);
        var row = deleted.GetProperty("items").EnumerateArray().Should()
            .ContainSingle(i => i.GetProperty("slug").GetString() == slug).Subject;
        row.GetProperty("deletedAt").ValueKind.Should().Be(JsonValueKind.String);

        (await client.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ListSlugsAsync(client, "/api/requests?deleted=true")).Should().NotContain(slug);
        (await ListSlugsAsync(client, "/api/requests")).Should().Contain(slug);
    }

    [Fact]
    public async Task Erasing_removes_the_request_and_a_live_request_cannot_be_erased_in_one_call()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);

        (await client.DeleteAsync($"/api/requests/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the live request survived the erase call");

        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        (await StoredAsync(tenant, slug)).Should().NotBeNull("the erase has a deleted request to remove");

        (await client.DeleteAsync($"/api/requests/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await StoredAsync(tenant, slug)).Should().BeNull();
        (await client.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Creating_over_a_deleted_slug_erases_the_deleted_one_and_makes_a_new_request_with_a_new_id()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        var oldId = (await StoredAsync(tenant, slug))!.Id;
        await client.DeleteAsync($"/api/requests/{slug}", Ct);

        var again = await client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector, name: "Second"), Ct);

        again.StatusCode.Should().Be(HttpStatusCode.OK, "a create after a delete answers as it always did");
        var stored = await StoredAsync(tenant, slug);
        stored!.Name.Should().Be("Second");
        stored.DeletedAt.Should().BeNull();
        stored.Id.Should().NotBe(oldId, "the new request is a new document, so nothing keyed to the old id follows it");
        (await CountAsync(tenant, slug)).Should().Be(1);

        (await client.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var rows = await AuditAsync(tenant, slug);
        rows.Should().ContainSingle(r => r.Action == "request.erased")
            .Which.Metadata!["reason"].ToString().Should().Be("slug reused");

        var third = await client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector, name: "Third"), Ct);
        third.StatusCode.Should().Be(HttpStatusCode.OK, "a save over a live slug is an update, as it always was");
        (await StoredAsync(tenant, slug))!.Id.Should().Be(stored.Id, "an update keeps the id");
    }

    [Fact]
    public async Task Restore_is_refused_while_the_connector_the_request_names_is_deleted_and_works_once_it_is_back()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        (await client.DeleteAsync($"/api/connectors/{connector}", Ct)).IsSuccessStatusCode.Should().BeTrue();

        var refused = await client.PostAsync($"/api/requests/{slug}/restore", null, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"No connector with the slug '{connector}'");
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().NotBeNull("the refused restore left it deleted");

        (await client.PostAsync($"/api/connectors/{connector}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Restore_is_refused_when_the_connector_the_request_names_was_erased()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await client.DeleteAsync($"/api/connectors/{connector}", Ct);
        (await client.DeleteAsync($"/api/connectors/{connector}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var refused = await client.PostAsync($"/api/requests/{slug}/restore", null, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task The_delete_the_restore_and_the_erase_each_leave_an_audit_row()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);

        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await client.PostAsync($"/api/requests/{slug}/restore", null, Ct);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await client.DeleteAsync($"/api/requests/{slug}/erase", Ct);

        var rows = await AuditAsync(tenant, slug);

        rows.Select(r => r.Action).Should().BeEquivalentTo(
            ["request.created", "request.deleted", "request.restored", "request.deleted", "request.erased"]);
    }

    [Fact]
    public async Task The_deleted_list_the_restore_and_the_erase_need_the_manage_capability()
    {
        var (tenant, admin, connector) = await ArrangeAsync();
        var slug = await CreateAsync(admin, connector);
        await admin.DeleteAsync($"/api/requests/{slug}", Ct);
        var viewer = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ViewConnectors)]);
        var manager = await _callers.ClientAsync(tenant, [await _callers.RoleAsync(SystemCapabilities.ManageRequests)]);

        (await viewer.GetAsync("/api/requests?deleted=true", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.DeleteAsync($"/api/requests/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().NotBeNull("the refused calls changed nothing");

        (await ListSlugsAsync(manager, "/api/requests?deleted=true")).Should().Contain(slug, "the control: the capability that deletes also lists and restores");
        (await manager.PostAsync($"/api/requests/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await manager.DeleteAsync($"/api/requests/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await manager.DeleteAsync($"/api/requests/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_save_that_waits_behind_a_delete_creates_a_new_request_and_does_not_bring_the_old_one_back()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        var oldId = (await StoredAsync(tenant, slug))!.Id;
        await using var holder = await HoldAsync(tenant, slug);

        var save = client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector, name: "Renamed"), Ct);
        (await WaitingOnAdvisoryLockAsync(RequestLock.Key(tenant, slug))).Should().BeTrue("a save takes the slug's lock before it reads the request");
        await MarkAsync(holder, slug, deleted: true);

        (await save).StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await StoredAsync(tenant, slug);
        stored!.Id.Should().NotBe(oldId, "the save read after the delete committed, so it was a create over a deleted slug");
        stored.DeletedAt.Should().BeNull();
        stored.Name.Should().Be("Renamed");
        (await CountAsync(tenant, slug)).Should().Be(1);
    }

    [Fact]
    public async Task A_delete_that_waits_behind_a_delete_answers_404()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await using var holder = await HoldAsync(tenant, slug);

        var second = client.DeleteAsync($"/api/requests/{slug}", Ct);
        (await WaitingOnAdvisoryLockAsync(RequestLock.Key(tenant, slug))).Should().BeTrue("a delete takes the slug's lock before it reads");
        await MarkAsync(holder, slug, deleted: true);

        (await second).StatusCode.Should().Be(HttpStatusCode.NotFound, "it read after the first delete committed");
        var rows = await AuditAsync(tenant, slug);
        rows.Should().ContainSingle(r => r.Action == "request.created", "the control: the audit read finds the request's rows");
        rows.Should().NotContain(r => r.Action == "request.deleted", "the holder deleted it and wrote no row, and the second delete found nothing to do");
    }

    [Fact]
    public async Task A_restore_that_waits_behind_an_erase_answers_404_and_restores_nothing()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await using var holder = await HoldAsync(tenant, slug);

        var restore = client.PostAsync($"/api/requests/{slug}/restore", null, Ct);
        (await WaitingOnAdvisoryLockAsync(RequestLock.Key(tenant, slug))).Should().BeTrue("a restore takes the slug's lock before it reads");
        holder.Delete(await holder.Query<RequestDefinition>().FirstAsync(r => r.Slug == slug, Ct));
        await holder.SaveChangesAsync(Ct);

        (await restore).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await StoredAsync(tenant, slug)).Should().BeNull("what was erased is not brought back");
    }

    [Fact]
    public async Task An_erase_that_waits_behind_a_restore_answers_404_and_destroys_nothing()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await using var holder = await HoldAsync(tenant, slug);

        var erase = client.DeleteAsync($"/api/requests/{slug}/erase", Ct);
        (await WaitingOnAdvisoryLockAsync(RequestLock.Key(tenant, slug))).Should().BeTrue("an erase takes the slug's lock before it reads");
        await MarkAsync(holder, slug, deleted: false);

        (await erase).StatusCode.Should().Be(HttpStatusCode.NotFound, "the request is live again, and erase only takes a deleted one");
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().BeNull();
    }

    [Fact]
    public async Task A_save_that_waits_behind_a_connector_delete_is_refused_naming_the_connector()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        await using var holder = await HoldKeyAsync(tenant, ConnectorLock.Key(tenant, connector));
        var slug = Names.Slug();

        var save = client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector), Ct);
        (await WaitingOnAdvisoryLockAsync(ConnectorLock.Key(tenant, connector))).Should().BeTrue("a save takes the connector's lock before it reads the connector");
        await MarkConnectorDeletedAsync(holder, connector);

        var refused = await save;
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"No connector with the slug '{connector}'");
        (await StoredAsync(tenant, slug)).Should().BeNull("no request committed naming a connector deleted at that moment");
    }

    [Fact]
    public async Task A_restore_that_waits_behind_a_connector_delete_is_refused_naming_the_connector()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = await CreateAsync(client, connector);
        await client.DeleteAsync($"/api/requests/{slug}", Ct);
        await using var holder = await HoldKeyAsync(tenant, ConnectorLock.Key(tenant, connector));

        var restore = client.PostAsync($"/api/requests/{slug}/restore", null, Ct);
        (await WaitingOnAdvisoryLockAsync(ConnectorLock.Key(tenant, connector))).Should().BeTrue("a restore takes the connector's lock before it reads the connector");
        await MarkConnectorDeletedAsync(holder, connector);

        var refused = await restore;
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"No connector with the slug '{connector}'");
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().NotBeNull("the refused restore left it deleted");
    }

    [Fact]
    public async Task Restore_judges_the_stored_request_by_the_rules_a_save_applies_now()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var slug = Names.Slug();
        await _callers.StoreInTenantAsync(tenant, new RequestDefinition
        {
            Id = Guid.NewGuid(), Name = "Old", Slug = slug, ConnectorSlug = connector, Method = "TRACE",
            PathTemplate = "/feed", DeletedAt = DateTime.UtcNow,
        });

        var refused = await client.PostAsync($"/api/requests/{slug}/restore", null, Ct);

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("Method must be one of");
        (await StoredAsync(tenant, slug))!.DeletedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task The_slug_lock_of_another_tenant_does_not_block_a_save()
    {
        var (tenant, client, connector) = await ArrangeAsync();
        var other = await _callers.TenantAsync();
        var slug = Names.Slug();
        RequestLock.Key(tenant, slug).Should().NotBe(RequestLock.Key(other, slug), "the key carries the tenant");
        await using var holder = await HoldAsync(other, slug);

        var save = client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector), Ct);
        var finished = await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(10), Ct));

        finished.Should().BeSameAs(save, "the other tenant's lock on the same slug is a different lock");
        (await save).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<(string Tenant, HttpClient Client, string Connector)> ArrangeAsync()
    {
        var tenant = await _callers.TenantAsync();
        var client = await _callers.SuperAdminAsync(tenant);
        var connector = Names.Slug();
        var created = await client.PostAsJsonAsync("/api/connectors", new
        {
            name = "Company Jira",
            slug = connector,
            baseUrl = $"https://{connector}.example",
            auth = "None",
            settings = new Dictionary<string, string>(),
            enabled = true,
            probePath = "/",
        }, Ct);
        created.IsSuccessStatusCode.Should().BeTrue("got {0}: {1}", created.StatusCode, await created.Content.ReadAsStringAsync(Ct));
        return (tenant, client, connector);
    }

    private static object RequestBody(string slug, string connector, string name = "Post it") => new
    {
        name,
        slug,
        connectorSlug = connector,
        method = "POST",
        pathTemplate = "/feed",
        headerTemplates = new Dictionary<string, string>(),
        bodyTemplate = "{\"t\":\"{{Title}}\"}",
    };

    private static async Task<string> CreateAsync(HttpClient client, string connector)
    {
        var slug = Names.Slug();
        var res = await client.PostAsJsonAsync("/api/requests", RequestBody(slug, connector), Ct);
        res.IsSuccessStatusCode.Should().BeTrue("got {0}: {1}", res.StatusCode, await res.Content.ReadAsStringAsync(Ct));
        return slug;
    }

    private static async Task<JsonElement> DryRunAsync(HttpClient client, string slug, Guid entry)
    {
        var res = await client.PostAsync($"/api/requests/{slug}/dry-run/{entry}", null, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        return await res.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private async Task<RequestDefinition?> StoredAsync(string tenant, string slug)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug, Ct);
    }

    private async Task<int> CountAsync(string tenant, string slug)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.Query<RequestDefinition>().CountAsync(r => r.Slug == slug, Ct);
    }

    private async Task<List<AuditEvent>> AuditAsync(string tenant, string slug)
    {
        await using var session = Store.QuerySession(tenant);
        return (await session.Query<AuditEvent>().Where(e => e.Action.StartsWith("request.")).ToListAsync(Ct))
            .Where(e => e.Metadata != null && e.Metadata["slug"].ToString() == slug)
            .OrderBy(e => e.CreatedAt)
            .ToList();
    }

    /// <summary>A session that holds the slug's lock until it saves or is disposed.</summary>
    private Task<IDocumentSession> HoldAsync(string tenant, string slug) => HoldKeyAsync(tenant, RequestLock.Key(tenant, slug));

    private async Task<IDocumentSession> HoldKeyAsync(string tenant, string key)
    {
        var holder = Store.LightweightSession(tenant);
        await holder.BeginTransactionAsync(Ct);
        await holder.QueryAsync<int>("select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", Ct, key);
        return holder;
    }

    /// <summary>Marks the connector deleted in the holder's transaction and commits it, which releases the lock.</summary>
    private static async Task MarkConnectorDeletedAsync(IDocumentSession holder, string connector)
    {
        var stored = await holder.Query<Connector>().FirstAsync(c => c.Slug == connector, Ct);
        stored.DeletedAt = DateTime.UtcNow;
        holder.Store(stored);
        await holder.SaveChangesAsync(Ct);
    }

    /// <summary>Marks the request deleted, or live again, in the holder's transaction and commits it, which releases the lock.</summary>
    private async Task MarkAsync(IDocumentSession holder, string slug, bool deleted)
    {
        var request = await holder.Query<RequestDefinition>().FirstAsync(r => r.Slug == slug, Ct);
        request.DeletedAt = deleted ? DateTime.UtcNow : null;
        holder.Store(request);
        await holder.SaveChangesAsync(Ct);
    }

    /// <summary>
    /// Whether a session is waiting on this advisory key, polled for up to ten seconds. The key is
    /// matched through the halves Postgres splits it into, so a lock another test holds is not it.
    /// </summary>
    private async Task<bool> WaitingOnAdvisoryLockAsync(string key)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await CountWaitingAsync(key) > 0) return true;
            await Task.Delay(50, Ct);
        }

        return false;
    }

    private async Task<int> CountWaitingAsync(string key)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select count(*) from pg_locks where locktype = 'advisory' and granted = false "
            + "and ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key::text, 0)";
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "key";
        parameter.Value = key;
        cmd.Parameters.Add(parameter);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct));
    }

    private static async Task<List<string>> ListSlugsAsync(HttpClient client, string url)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(url + (url.Contains('?') ? "&" : "?") + "pageSize=100", Ct);
        return page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()!).ToList();
    }

    private static class Names
    {
        internal static string Slug() => "rd" + Guid.NewGuid().ToString("n")[..10];
    }
}
