using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using barakoCMS.Features.Connectors;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Connectors;

/// <summary>
/// Deleting a connector keeps it and its encrypted secrets through a restore window. Restore brings
/// both back, erase removes both, and nothing reads or uses the secrets while it is deleted.
/// </summary>
/// <remarks>
/// Each test runs in a tenant of its own, so a list or an export holds only what the test made.
/// Every assertion about what is gone first asserts that the thing existed.
/// </remarks>
[Collection("Integration1")]
public class ConnectorSoftDeleteTests : IAsyncLifetime
{
    private const string Token = "tok_kept_through_the_window";
    private const string Rotated = "tok_rotated_before_the_delete";

    private readonly IntegrationTestFixture _factory;
    private readonly ConfigCallers _callers;
    private readonly List<string> _hosts = [];

    public ConnectorSoftDeleteTests(IntegrationTestFixture factory)
    {
        _factory = factory;
        _callers = new ConfigCallers(factory);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (var host in _hosts) OAuthProviderStub.Forget(host);
        return ValueTask.CompletedTask;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _factory.Services.GetRequiredService<IDocumentStore>();

    private WebApplicationFactory<Program> Host => OAuthProviderStub.HostFor(_factory);

    [Fact]
    public async Task Deleting_keeps_the_connector_and_its_secret_and_restore_brings_back_a_working_one()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });
        var kept = await StoredAsync(tenant, slug);

        (await SecretsAsync(tenant, kept.Id)).Should().NotBeEmpty("the connector was created with a secret, so the delete has one to keep");

        (await client.DeleteAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var deleted = await StoredAsync(tenant, slug);
        deleted.DeletedAt.Should().NotBeNull("a delete marks the connector, it does not remove it");
        (await SecretsAsync(tenant, kept.Id)).Should().HaveCount(1, "the secret stays encrypted where it was through the restore window");

        var restored = await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        (await restored.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("slug").GetString().Should().Be(slug);
        (await client.GetAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await SendAsync(tenant, slug, host);

        result.Succeeded.Should().BeTrue("got: {0}", result.Error);
        OAuthProviderStub.CallsTo(host).Should().ContainSingle()
            .Which.Authorization.Should().Be($"Bearer {Token}", "the restored secret is the one that was kept");
    }

    [Fact]
    public async Task A_deleted_connector_refuses_a_send_and_nothing_goes_out()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });

        (await SendAsync(tenant, slug, host)).Succeeded.Should().BeTrue("the control: the live connector sends");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1);

        (await client.DeleteAsync($"/api/connectors/{slug}", Ct)).IsSuccessStatusCode.Should().BeTrue();

        var result = await SendAsync(tenant, slug, host);

        result.Succeeded.Should().BeFalse();
        result.Error.Should().Contain(slug).And.Contain("deleted");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(1, "the refused send never reached the provider");
    }

    [Fact]
    public async Task A_deleted_connector_is_gone_from_the_list_and_every_route_that_takes_its_slug()
    {
        var (_, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), new() { ["Token"] = Token });

        (await ListSlugsAsync(client, "/api/connectors")).Should().Contain(slug, "the control: it is listed while live");
        (await client.GetAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.DeleteAsync($"/api/connectors/{slug}", Ct)).IsSuccessStatusCode.Should().BeTrue();

        (await ListSlugsAsync(client, "/api/connectors")).Should().NotContain(slug);
        (await client.GetAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync($"/api/connectors/{slug}/test", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PutAsJsonAsync($"/api/connectors/{slug}", Body(slug, Api(), null), Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var deleted = await client.GetFromJsonAsync<JsonElement>("/api/connectors?deleted=true&pageSize=100", Ct);
        var row = deleted.GetProperty("items").EnumerateArray().Should().ContainSingle(i => i.GetProperty("slug").GetString() == slug).Subject;
        row.GetProperty("deletedAt").ValueKind.Should().Be(JsonValueKind.String);
    }

    [Fact]
    public async Task Erasing_removes_the_connector_and_every_secret_row()
    {
        var (tenant, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), new() { ["Token"] = Token });
        var id = (await StoredAsync(tenant, slug)).Id;
        await client.DeleteAsync($"/api/connectors/{slug}", Ct);

        (await SecretsAsync(tenant, id)).Should().NotBeEmpty("the erase has a secret row to remove");

        (await client.DeleteAsync($"/api/connectors/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await SecretsAsync(tenant, id)).Should().BeEmpty();
        await using (var check = Store.QuerySession(tenant))
        {
            (await check.Query<Connector>().AnyAsync(c => c.Slug == slug, Ct)).Should().BeFalse();
        }

        (await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_live_connector_cannot_be_erased_in_one_call()
    {
        var (tenant, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), new() { ["Token"] = Token });
        var id = (await StoredAsync(tenant, slug)).Id;

        (await client.DeleteAsync($"/api/connectors/{slug}/erase", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.GetAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SecretsAsync(tenant, id)).Should().HaveCount(1);
    }

    [Fact]
    public async Task The_delete_the_restore_and_the_erase_each_leave_an_audit_row_without_the_secret()
    {
        var (tenant, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), new() { ["Token"] = Token });

        await client.DeleteAsync($"/api/connectors/{slug}", Ct);
        await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct);
        await client.DeleteAsync($"/api/connectors/{slug}", Ct);
        await client.DeleteAsync($"/api/connectors/{slug}/erase", Ct);

        var rows = await AuditAsync(tenant, slug);

        rows.Select(r => r.Action).Should().BeEquivalentTo(
            ["connector.created", "connector.deleted", "connector.restored", "connector.deleted", "connector.erased"]);
        JsonSerializer.Serialize(rows).Should().NotContain(Token, "an audit row names the secrets held and never a value");
    }

    [Fact]
    public async Task A_rotated_secret_comes_back_as_the_kept_value_and_the_old_one_does_not()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });
        var id = (await StoredAsync(tenant, slug)).Id;

        var put = await client.PutAsJsonAsync($"/api/connectors/{slug}", Body(slug, host, new() { ["Token"] = Rotated }), Ct);
        put.IsSuccessStatusCode.Should().BeTrue(await put.Content.ReadAsStringAsync(Ct));

        await client.DeleteAsync($"/api/connectors/{slug}", Ct);
        await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct);

        var rows = await SecretsAsync(tenant, id);
        rows.Should().HaveCount(1, "a rotation replaces the row, so there is nothing older to bring back");

        (await SendAsync(tenant, slug, host)).Succeeded.Should().BeTrue();
        OAuthProviderStub.CallsTo(host).Should().ContainSingle()
            .Which.Authorization.Should().Be($"Bearer {Rotated}").And.NotBe($"Bearer {Token}");
    }

    [Fact]
    public async Task A_cleared_secret_does_not_come_back_on_restore()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });
        var id = (await StoredAsync(tenant, slug)).Id;
        (await SecretsAsync(tenant, id)).Should().NotBeEmpty();

        await client.PutAsJsonAsync($"/api/connectors/{slug}", Body(slug, host, new() { ["Token"] = "" }), Ct);
        await client.DeleteAsync($"/api/connectors/{slug}", Ct);
        await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct);

        (await SecretsAsync(tenant, id)).Should().BeEmpty("restore brings back what was kept and nothing else");
        (await StoredAsync(tenant, slug)).SecretKeys.Should().BeEmpty();
    }

    [Fact]
    public async Task Creating_over_a_deleted_slug_still_works_and_erases_the_deleted_one_with_its_secrets()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = Names.Slug();
        var first = await client.PostAsJsonAsync("/api/connectors", Body(slug, host, new() { ["Token"] = Token }), Ct);
        first.IsSuccessStatusCode.Should().BeTrue(await first.Content.ReadAsStringAsync(Ct));
        var oldId = (await StoredAsync(tenant, slug)).Id;
        (await SecretsAsync(tenant, oldId)).Should().NotBeEmpty("the deleted connector holds a secret the new one must not inherit");
        await client.DeleteAsync($"/api/connectors/{slug}", Ct);

        var again = await client.PostAsJsonAsync("/api/connectors", Body(slug, host, null, name: "Second"), Ct);

        again.StatusCode.Should().Be(first.StatusCode, "a create after a delete answers as it always did");
        var stored = await StoredAsync(tenant, slug);
        stored.Name.Should().Be("Second");
        stored.DeletedAt.Should().BeNull();
        stored.Id.Should().NotBe(oldId, "the new connector is a new document, so nothing keyed to the old id follows it");
        (await SecretsAsync(tenant, stored.Id)).Should().BeEmpty("the secret of the deleted connector was erased, not handed on");
        (await SecretsAsync(tenant, oldId)).Should().BeEmpty("the deleted connector's secret rows went with it");
        await using (var check = Store.QuerySession(tenant))
        {
            (await check.Query<Connector>().CountAsync(c => c.Slug == slug, Ct)).Should().Be(1);
        }

        (await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var rows = await AuditAsync(tenant, slug);
        rows.Should().ContainSingle(r => r.Action == "connector.erased")
            .Which.Metadata!["reason"].ToString().Should().Be("slug reused");

        var third = await client.PostAsJsonAsync("/api/connectors", Body(slug, host, null, name: "Third"), Ct);
        third.StatusCode.Should().Be(HttpStatusCode.Conflict, "the slug is live again, so a second create over it is refused");
    }

    [Fact]
    public async Task A_connector_slugged_deleted_is_still_read_by_its_slug()
    {
        var (_, client) = await TenantClientAsync();
        var created = await client.PostAsJsonAsync("/api/connectors", Body("deleted", Api(), null), Ct);
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync(Ct));

        var read = await client.GetAsync("/api/connectors/deleted", Ct);

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await read.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("slug").GetString().Should().Be("deleted");
    }

    [Fact]
    public async Task The_deleted_list_needs_the_manage_capability_as_well_as_the_view_one()
    {
        var tenant = await _callers.TenantAsync();
        var viewer = await _callers.ClientAsync(
            tenant, [await _callers.RoleAsync(SystemCapabilities.ViewConnectors)]);

        (await viewer.GetAsync("/api/connectors", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the control: the live list is open to a viewer");
        (await viewer.GetAsync("/api/connectors?deleted=true", Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_update_that_waits_behind_a_delete_answers_404_and_does_not_bring_the_connector_back()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, null);

        await using var holder = Store.LightweightSession(tenant);
        await holder.BeginTransactionAsync(Ct);
        await holder.QueryAsync<int>(
            "select 1 from pg_advisory_xact_lock(hashtextextended(?, 0))", Ct, ConnectorLock.Key(tenant, slug));

        var update = client.PutAsJsonAsync($"/api/connectors/{slug}", Body(slug, host, null, name: "Renamed"), Ct);
        (await WaitingOnAdvisoryLockAsync(ConnectorLock.Key(tenant, slug))).Should().BeTrue("the update takes the slug's lock before it reads the connector");

        var connector = await holder.Query<Connector>().FirstAsync(c => c.Slug == slug, Ct);
        connector.DeletedAt = DateTime.UtcNow;
        holder.Store(connector);
        await holder.SaveChangesAsync(Ct);

        (await update).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var stored = await StoredAsync(tenant, slug);
        stored.DeletedAt.Should().NotBeNull("the update that loaded before the delete must not store the connector back live");
        stored.Name.Should().NotBe("Renamed");
    }

    [Fact]
    public async Task A_sender_handed_a_connector_marked_deleted_refuses_to_send_probe_or_fetch()
    {
        var tenant = await _callers.TenantAsync();
        var host = Api();
        var live = new Connector { Id = Guid.NewGuid(), Slug = "held", Name = "Held", BaseUrl = $"https://{host}", Auth = ConnectorAuth.None };
        var deleted = new Connector
        {
            Id = live.Id, Slug = live.Slug, Name = live.Name, BaseUrl = live.BaseUrl, Auth = ConnectorAuth.None, DeletedAt = DateTime.UtcNow,
        };
        var composed = new ComposedRequest("POST", $"https://{host}/things", new(), "{}", "application/json");
        await using var session = Store.QuerySession(tenant);
        var sender = OAuthConnectors.Sender(Host.Services, session, new ConnectorTokenCache(TimeProvider.System));

        (await sender.SendAsync(live, composed, SuccessRule.TwoHundredRange, null, Ct)).Succeeded.Should().BeTrue("the control: the same connector sends while live");
        (await sender.FetchAsync(live, composed, 1000, Ct)).Succeeded.Should().BeTrue("and fetches");
        OAuthProviderStub.CallsTo(host).Should().HaveCount(2);

        var send = await sender.SendAsync(deleted, composed, SuccessRule.TwoHundredRange, null, Ct);
        var fetch = await sender.FetchAsync(deleted, composed, 1000, Ct);
        var probe = await sender.ProbeAsync(deleted, Ct);

        send.Succeeded.Should().BeFalse();
        send.Error.Should().Contain("deleted");
        fetch.Succeeded.Should().BeFalse();
        probe.Succeeded.Should().BeFalse();
        OAuthProviderStub.CallsTo(host).Should().HaveCount(2, "none of the three reached the provider");
    }

    [Fact]
    public async Task A_config_document_naming_a_deleted_slug_plans_a_create_with_a_note_and_applies_over_it()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });
        var oldId = (await StoredAsync(tenant, slug)).Id;
        (await SecretsAsync(tenant, oldId)).Should().NotBeEmpty();
        await client.DeleteAsync($"/api/connectors/{slug}", Ct);

        var document = new
        {
            version = 1,
            connectors = new Dictionary<string, object>
            {
                [slug] = new { name = "From a file", baseUrl = "https://file.example.net", auth = "None", enabled = true },
            },
        };

        var (_, plan) = await ConfigCallers.PlanAsync(client, document);
        ConfigCallers.Changes(plan).Should().Equal($"connectors/{slug} create");
        plan.ToString().Should().Contain("held by a deleted connector");

        var (applied, body) = await ConfigCallers.ApplyAsync(client, document);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, body.ToString());

        var stored = await StoredAsync(tenant, slug);
        stored.Name.Should().Be("From a file");
        stored.DeletedAt.Should().BeNull();
        stored.Id.Should().NotBe(oldId);
        (await SecretsAsync(tenant, oldId)).Should().BeEmpty("the deleted connector's secrets were erased, not carried over");
        (await AuditAsync(tenant, slug)).Should().ContainSingle(r => r.Action == "connector.erased");
    }

    [Fact]
    public async Task Creating_over_a_live_slug_is_still_a_conflict()
    {
        var (_, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, null);

        (await client.PostAsJsonAsync("/api/connectors", Body(slug, host, null), Ct)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_request_cannot_name_a_deleted_connector()
    {
        var (_, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), null);

        var body = new
        {
            name = "Post it",
            slug = Names.Slug(),
            connectorSlug = slug,
            method = "POST",
            pathTemplate = "/feed",
            headerTemplates = new Dictionary<string, string>(),
            bodyTemplate = (string?)null,
        };
        (await client.PostAsJsonAsync("/api/requests", body, Ct)).IsSuccessStatusCode.Should().BeTrue("the control: a live connector can be named");

        await client.DeleteAsync($"/api/connectors/{slug}", Ct);

        var refused = await client.PostAsJsonAsync("/api/requests", body with { slug = Names.Slug() }, Ct);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain($"No connector with the slug '{slug}'");
    }

    [Fact]
    public async Task A_config_export_leaves_out_a_deleted_connector()
    {
        var (_, client) = await TenantClientAsync();
        var slug = await CreateAsync(client, Api(), new() { ["Token"] = Token });

        var (_, before) = await ConfigCallers.ExportAsync(client, "connectors");
        before.ToString().Should().Contain(slug, "the control: a live connector is exported");

        await client.DeleteAsync($"/api/connectors/{slug}", Ct);

        var (_, after) = await ConfigCallers.ExportAsync(client, "connectors");
        after.ToString().Should().NotContain(slug);
    }

    [Fact]
    public async Task A_config_apply_that_leaves_a_connector_out_deletes_it_and_keeps_its_secret_for_a_restore()
    {
        var (tenant, client) = await TenantClientAsync();
        var host = Api();
        var slug = await CreateAsync(client, host, new() { ["Token"] = Token });
        var id = (await StoredAsync(tenant, slug)).Id;
        (await SecretsAsync(tenant, id)).Should().NotBeEmpty();

        var document = new
        {
            version = 1,
            connectors = new Dictionary<string, object>
            {
                [Names.Slug()] = new { name = "Other", baseUrl = "https://other.example.net", auth = "None", enabled = true },
            },
        };
        var (applied, plan) = await ConfigCallers.ApplyAsync(client, document, allowDestructive: true);
        applied.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());

        (await StoredAsync(tenant, slug)).DeletedAt.Should().NotBeNull();
        (await SecretsAsync(tenant, id)).Should().HaveCount(1, "the file deleted the connector, and a delete keeps the secret");
        (await client.GetAsync($"/api/connectors/{slug}", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.PostAsync($"/api/connectors/{slug}/restore", null, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(tenant, slug, host)).Succeeded.Should().BeTrue();
    }

    private async Task<(string Tenant, HttpClient Client)> TenantClientAsync()
    {
        var tenant = await _callers.TenantAsync();
        return (tenant, await _callers.SuperAdminAsync(tenant));
    }

    /// <summary>A host the stub answers for with a 200, forgotten when the test ends.</summary>
    private string Api()
    {
        var host = $"sd{Guid.NewGuid().ToString("n")[..10]}.example";
        OAuthProviderStub.Route(host, (_, _) => Task.FromResult(OAuthProviderStub.Json(HttpStatusCode.OK, "{}")));
        _hosts.Add(host);
        return host;
    }

    private static object Body(string slug, string host, Dictionary<string, string>? secrets, string name = "Company Jira") => new
    {
        name,
        slug,
        baseUrl = $"https://{host}",
        auth = secrets is null ? "None" : "BearerToken",
        settings = new Dictionary<string, string>(),
        enabled = true,
        probePath = "/",
        secrets,
    };

    private async Task<string> CreateAsync(HttpClient client, string host, Dictionary<string, string>? secrets)
    {
        var slug = Names.Slug();
        var res = await client.PostAsJsonAsync("/api/connectors", Body(slug, host, secrets), Ct);
        res.IsSuccessStatusCode.Should().BeTrue("got {0}: {1}", res.StatusCode, await res.Content.ReadAsStringAsync(Ct));
        return slug;
    }

    private async Task<Connector> StoredAsync(string tenant, string slug)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.Query<Connector>().FirstAsync(c => c.Slug == slug, Ct);
    }

    private async Task<IReadOnlyList<ConnectorSecret>> SecretsAsync(string tenant, Guid connectorId)
    {
        await using var session = Store.QuerySession(tenant);
        return await session.Query<ConnectorSecret>().Where(s => s.ConnectorId == connectorId).ToListAsync(Ct);
    }

    /// <summary>Sends through the stored connector the way a workflow would, whatever its state.</summary>
    private async Task<ConnectorCallResult> SendAsync(string tenant, string slug, string host)
    {
        await using var session = Store.QuerySession(tenant);
        var connector = await session.Query<Connector>().FirstAsync(c => c.Slug == slug, Ct);
        var sender = OAuthConnectors.Sender(Host.Services, session, new ConnectorTokenCache(TimeProvider.System));

        return await sender.SendAsync(
            connector, new ComposedRequest("POST", $"https://{host}/things", new(), "{}", "application/json"),
            SuccessRule.TwoHundredRange, null, Ct);
    }

    private async Task<List<AuditEvent>> AuditAsync(string tenant, string slug)
    {
        await using var session = Store.QuerySession(tenant);
        return (await session.Query<AuditEvent>().Where(e => e.Action.StartsWith("connector.")).ToListAsync(Ct))
            .Where(e => e.Metadata != null && e.Metadata["slug"].ToString() == slug)
            .OrderBy(e => e.CreatedAt)
            .ToList();
    }

    /// <summary>
    /// Whether a session is waiting on this advisory key, polled for up to ten seconds. The key is
    /// matched through the halves Postgres splits it into, so a lock another test holds is not it.
    /// </summary>
    private async Task<bool> WaitingOnAdvisoryLockAsync(string key)
    {
        await using var conn = Store.Storage.Database.CreateConnection();
        await conn.OpenAsync(Ct);
        for (var i = 0; i < 200; i++)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select count(*) from pg_locks where locktype = 'advisory' and not granted "
                + "and ((classid::bigint << 32) | objid::bigint) = hashtextextended(@key::text, 0)";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "key";
            parameter.Value = key;
            cmd.Parameters.Add(parameter);
            if (Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct)) > 0) return true;
            await Task.Delay(50, Ct);
        }

        return false;
    }

    private static async Task<List<string>> ListSlugsAsync(HttpClient client, string url)
    {
        var page = await client.GetFromJsonAsync<JsonElement>(url + "?pageSize=100", Ct);
        return page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()!).ToList();
    }

    private static class Names
    {
        internal static string Slug() => "sd" + Guid.NewGuid().ToString("n")[..10];
    }
}
