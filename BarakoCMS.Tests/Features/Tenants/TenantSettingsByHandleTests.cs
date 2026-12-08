using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A platform admin, or a manager of the tenant's account, sets another tenant's site mode and mail
/// sender by handle, because the API refuses a request whose tenant header differs from the token's.
/// Every read and write names the tenant of the route, so a write for one tenant leaves another's
/// entry, stream and mail row as they were.
/// </summary>
[Collection("Integration1")]
public class TenantSettingsByHandleTests
{
    private const string TenantKey = "re_other_tenant_key_nobody_should_read_back";

    private readonly IntegrationTestFixture _fixture;
    private static int _ip;

    public TenantSettingsByHandleTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NextIp()
    {
        var n = Interlocked.Increment(ref _ip);
        return $"10.77.{n / 250 % 250 + 1}.{n % 250 + 1}";
    }

    private async Task<HttpClient> PlatformAdminAsync()
    {
        var client = await _fixture.CreateClientAsync("SuperAdmin");
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    /// <summary>A tenant whose site entry is published with the given mode.</summary>
    private async Task<(string Slug, Guid EntryId)> TenantWithSiteAsync(string mode = "Live", Action<Tenant>? profile = null)
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct, profile);
        var admin = await TenantProfileSeed.AdminInAsync(_fixture, slug, Ct);
        await TenantProfileSeed.ApplySiteBlueprintAsync(admin, Ct);
        var id = await TenantProfileSeed.CreateSiteEntryAsync(
            admin, new Dictionary<string, object> { ["Name"] = $"Site of {slug}", ["Mode"] = mode }, Ct);
        await TenantProfileSeed.PublishAsync(admin, id, Ct);
        return (slug, id);
    }

    private async Task<Dictionary<string, object>> StoredDataAsync(string slug, Guid id) =>
        (await TenantProfileSeed.StoredEntryAsync(_fixture, slug, id, Ct)).Data;

    private async Task<string?> StoredModeAsync(string slug, Guid id) =>
        (await StoredDataAsync(slug, id)).FirstOrDefault(kv => kv.Key.Equals("Mode", StringComparison.OrdinalIgnoreCase)).Value?.ToString();

    private async Task<long> StreamVersionAsync(string slug, Guid id)
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession(slug);
        return (await session.Events.FetchStreamStateAsync(id, Ct))?.Version ?? 0;
    }

    private static Task<HttpResponseMessage> PutModeAsync(HttpClient client, string slug, string mode, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/tenants/{slug}/site-mode")
        {
            Content = JsonContent.Create(new { mode }),
        };
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return client.SendAsync(request, Ct);
    }

    private async Task StoreAsync(params object[] documents)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentStore>().LightweightSession();
        foreach (var document in documents)
            session.Store(document);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<HttpClient> TenantAdminOfAsync(string slug)
    {
        var userId = Guid.NewGuid();
        var username = TestNames.Slug("u");
        await StoreAsync(
            new User { Id = userId, Username = username, Email = $"{TestNames.Slug("m")}@example.com" },
            new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug,
                Status = MembershipStatus.Active, RoleIds = [SystemRoles.AdminRoleId],
            });

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            _fixture.CreateToken(
                roles: ["Admin"],
                userId: userId.ToString(),
                additionalClaims: new Dictionary<string, string> { ["tenant"] = slug, ["Username"] = username }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    private async Task<Guid> AccountAsync()
    {
        var account = new TenantAccount { Id = Guid.NewGuid(), Slug = TestNames.Slug("ac"), Name = "Account" };
        await StoreAsync(account);
        return account.Id;
    }

    private async Task<HttpClient> ManagerOfAsync(Guid accountId)
    {
        var userId = Guid.NewGuid();
        await StoreAsync(
            new User { Id = userId, Username = $"tf-{userId:N}"[..14], Email = $"tf-{userId:N}@example.com", RoleIds = [] },
            new TenantAccountManager { Id = Guid.NewGuid(), AccountId = accountId, UserId = userId });

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", _fixture.CreateToken(roles: [$"Account Manager {userId:N}"], userId: userId.ToString()));
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    private async Task<ResolvedEmailSettings> ResolveAsync(string slug)
    {
        using var scope = _fixture.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TenantContext>().Slug = slug;
        return await scope.ServiceProvider.GetRequiredService<IEmailSettingsProvider>().GetForTenantAsync(slug, Ct);
    }

    private async Task<EmailSettings?> EmailRowAsync(string slug)
    {
        using var scope = _fixture.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .LoadAsync<EmailSettings>(EmailSettings.IdForTenant(slug), Ct);
    }

    // Site mode

    [Fact]
    public async Task A_platform_admin_sets_another_tenants_site_mode_and_a_second_tenant_is_untouched()
    {
        var (a, entryA) = await TenantWithSiteAsync("Live");
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var versionA = await StreamVersionAsync(a, entryA);
        var dataA = await StoredDataAsync(a, entryA);
        var admin = await PlatformAdminAsync();

        var response = await PutModeAsync(admin, b, "Private");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("tenant").GetString().Should().Be(b);
        body.GetProperty("mode").GetString().Should().Be("Private");
        body.GetProperty("entryId").GetGuid().Should().Be(entryB);

        (await StoredModeAsync(b, entryB)).Should().Be("Private");
        (await StoredDataAsync(b, entryB))["Name"].ToString().Should().Be($"Site of {b}", "the rest of the entry is stored as it was");
        (await StoredModeAsync(a, entryA)).Should().Be("Live", "the write was for tenant B");
        (await StoredDataAsync(a, entryA)).Should().BeEquivalentTo(dataA);
        (await StreamVersionAsync(a, entryA)).Should().Be(versionA, "nothing was appended to tenant A's entry");
    }

    [Fact]
    public async Task The_mode_write_is_recorded_in_the_named_tenants_audit_log()
    {
        var (a, _) = await TenantWithSiteAsync("Live");
        var (b, _) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();

        (await PutModeAsync(admin, b, "Holding")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var entries = await session.Query<AuditEvent>().Where(e => e.Action == "tenant.site_mode_changed").ToListAsync(Ct);
        entries.Should().NotBeEmpty();
        entries.Should().Contain(e => e.TenantSlug == b);
        entries.Should().NotContain(e => e.TenantSlug == a);
    }

    [Fact]
    public async Task The_site_mode_read_answers_the_named_tenants_mode_and_an_etag_that_moves_with_a_write()
    {
        var (a, _) = await TenantWithSiteAsync("Holding");
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();

        var readA = await admin.GetAsync($"/api/tenants/{a}/site-mode", Ct);
        var readB = await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct);

        readA.StatusCode.Should().Be(HttpStatusCode.OK);
        (await readA.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mode").GetString().Should().Be("Holding");
        var bodyB = await readB.Content.ReadFromJsonAsync<JsonElement>(Ct);
        bodyB.GetProperty("mode").GetString().Should().Be("Live");
        bodyB.GetProperty("entryId").GetGuid().Should().Be(entryB);
        var before = readB.Headers.ETag?.Tag;
        before.Should().NotBeNullOrEmpty("a write is held to the version the console read");

        (await PutModeAsync(admin, b, "Private", before)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = (await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct)).Headers.ETag?.Tag;
        after.Should().NotBeNullOrEmpty().And.NotBe(before);
    }

    [Fact]
    public async Task A_stale_If_Match_is_refused_with_412_and_leaves_the_mode()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();
        var etag = (await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct)).Headers.ETag!.Tag;

        (await PutModeAsync(admin, b, "Holding", etag)).StatusCode.Should().Be(HttpStatusCode.OK);
        var stale = await PutModeAsync(admin, b, "Private", etag);

        stale.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed, await stale.Content.ReadAsStringAsync(Ct));
        (await StoredModeAsync(b, entryB)).Should().Be("Holding", "the second write named a version that was already replaced");
    }

    [Fact]
    public async Task An_If_Match_that_is_not_an_etag_is_refused_with_400_and_leaves_the_mode()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();

        var response = await PutModeAsync(admin, b, "Private", "not-an-etag");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredModeAsync(b, entryB)).Should().Be("Live");
    }

    [Theory]
    [InlineData("Maintenance")]
    [InlineData("live")]
    [InlineData("")]
    public async Task A_mode_other_than_Live_Holding_or_Private_is_refused_and_leaves_the_entry(string mode)
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();

        var response = await PutModeAsync(admin, b, mode);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await StoredModeAsync(b, entryB)).Should().Be("Live");
    }

    [Fact]
    public async Task A_tenant_with_no_published_site_entry_reads_a_null_mode_and_refuses_a_write_with_404()
    {
        var bare = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();

        var read = await admin.GetAsync($"/api/tenants/{bare}/site-mode", Ct);
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await read.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("mode").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("entryId").ValueKind.Should().Be(JsonValueKind.Null);

        var write = await PutModeAsync(admin, bare, "Private");
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await write.Content.ReadAsStringAsync(Ct)).Should().Contain("no published site entry");
    }

    // Mail sender

    [Fact]
    public async Task A_platform_admin_sets_another_tenants_sender_and_a_second_tenant_keeps_its_own_override()
    {
        var a = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var b = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();
        (await admin.PutAsJsonAsync($"/api/tenants/{a}/email",
            new { apiKey = "re_tenant_a_key_value", fromAddress = "hello@tenant-a.example" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var rowA = await EmailRowAsync(a);

        var put = await admin.PutAsJsonAsync($"/api/tenants/{b}/email",
            new { apiKey = TenantKey, fromAddress = "hello@tenant-b.example" }, Ct);

        var text = await put.Content.ReadAsStringAsync(Ct);
        put.StatusCode.Should().Be(HttpStatusCode.OK, text);
        text.Should().NotContain(TenantKey);
        using (var json = JsonDocument.Parse(text))
        {
            json.RootElement.GetProperty("tenant").GetString().Should().Be(b);
            json.RootElement.GetProperty("apiKeySet").GetBoolean().Should().BeTrue();
        }

        var rowB = await EmailRowAsync(b);
        rowB.Should().NotBeNull();
        rowB!.TenantSlug.Should().Be(b);
        rowB.ProtectedApiKey.Should().NotBeEmpty().And.NotContain(TenantKey);
        (await ResolveAsync(b)).ApiKey.Should().Be(TenantKey);
        (await ResolveAsync(b)).FromAddress.Should().Be("hello@tenant-b.example");

        var rowAAfter = await EmailRowAsync(a);
        rowAAfter!.FromAddress.Should().Be("hello@tenant-a.example");
        rowAAfter.ProtectedApiKey.Should().Be(rowA!.ProtectedApiKey);
        rowAAfter.UpdatedAt.Should().Be(rowA.UpdatedAt, "the write was for tenant B");
        (await ResolveAsync(a)).ApiKey.Should().Be("re_tenant_a_key_value");
    }

    [Fact]
    public async Task The_sender_read_for_another_tenant_never_returns_the_key()
    {
        var b = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();
        (await admin.PutAsJsonAsync($"/api/tenants/{b}/email",
            new { apiKey = TenantKey, fromAddress = "hello@tenant-b.example" }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var read = await admin.GetAsync($"/api/tenants/{b}/email", Ct);

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await read.Content.ReadAsStringAsync(Ct);
        text.Should().NotContain(TenantKey);
        using var json = JsonDocument.Parse(text);
        json.RootElement.GetProperty("tenant").GetString().Should().Be(b);
        json.RootElement.GetProperty("apiKeySet").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("fromAddress").GetString().Should().Be("hello@tenant-b.example");
        json.RootElement.EnumerateObject().Select(p => p.Name).Should().NotContain("apiKey");
    }

    [Fact]
    public async Task A_sender_that_is_not_one_clean_address_is_refused_for_another_tenant_too()
    {
        var b = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();

        var response = await admin.PutAsJsonAsync($"/api/tenants/{b}/email",
            new { fromAddress = "a@b.example\r\nBcc: victim@example.com" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EmailRowAsync(b)).Should().BeNull();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    public async Task The_default_tenant_has_no_override_and_is_told_where_the_host_default_lives(string method)
    {
        var admin = await PlatformAdminAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), "/api/tenants/default/email");
        if (method == "PUT")
            request.Content = JsonContent.Create(new { fromAddress = "t@x.example" });

        var response = await admin.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("/api/settings/email");
    }

    // Who may

    [Theory]
    [InlineData("GET", "site-mode")]
    [InlineData("PUT", "site-mode")]
    [InlineData("GET", "email")]
    [InlineData("PUT", "email")]
    public async Task An_unknown_handle_answers_404(string method, string route)
    {
        var admin = await PlatformAdminAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/tenants/{TestNames.Slug("nobody")}/{route}");
        if (method == "PUT")
            request.Content = JsonContent.Create(route == "email" ? (object)new { fromAddress = "t@x.example" } : new { mode = "Live" });

        var response = await admin.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("GET", "site-mode")]
    [InlineData("PUT", "site-mode")]
    [InlineData("GET", "email")]
    [InlineData("PUT", "email")]
    public async Task A_tenant_admin_of_one_tenant_cannot_read_or_write_another(string method, string route)
    {
        var (a, entryA) = await TenantWithSiteAsync("Live");
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var adminOfA = await TenantAdminOfAsync(a);
        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/tenants/{b}/{route}");
        if (method == "PUT")
            request.Content = JsonContent.Create(route == "email" ? (object)new { fromAddress = "t@x.example" } : new { mode = "Private" });

        var response = await adminOfA.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredModeAsync(b, entryB)).Should().Be("Live");
        (await StoredModeAsync(a, entryA)).Should().Be("Live");
        (await EmailRowAsync(b)).Should().BeNull();
    }

    [Fact]
    public async Task Without_a_token_the_by_handle_routes_are_refused()
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());

        (await client.GetAsync("/api/tenants/anything/site-mode", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/tenants/anything/email", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_manager_of_an_account_reaches_its_tenants_and_a_tenant_of_another_account_answers_404()
    {
        var mine = await AccountAsync();
        var theirs = await AccountAsync();
        var (inMine, entryMine) = await TenantWithSiteAsync("Live", t => t.AccountId = mine);
        var (inTheirs, entryTheirs) = await TenantWithSiteAsync("Live", t => t.AccountId = theirs);
        var manager = await ManagerOfAsync(mine);

        (await PutModeAsync(manager, inMine, "Holding")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await manager.PutAsJsonAsync($"/api/tenants/{inMine}/email", new { fromAddress = "m@mine.example" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await PutModeAsync(manager, inTheirs, "Private")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await manager.GetAsync($"/api/tenants/{inTheirs}/site-mode", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await manager.PutAsJsonAsync($"/api/tenants/{inTheirs}/email", new { fromAddress = "m@theirs.example" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await StoredModeAsync(inMine, entryMine)).Should().Be("Holding");
        (await StoredModeAsync(inTheirs, entryTheirs)).Should().Be("Live");
        (await EmailRowAsync(inTheirs)).Should().BeNull();
    }
}
