using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Content;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.SiteMode;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A platform admin, or a manager of the tenant's account, sets another tenant's site mode and mail
/// sender by handle, because the API refuses a request whose tenant header differs from the token's.
/// Every read and write names the tenant of the route, so a write for one tenant leaves another's
/// entry, stream and mail row as they were.
/// </summary>
[Collection("Integration2")]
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

    private async Task EditSiteTypeAsync(string slug, Action<ContentTypeDefinition> edit)
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(slug);
        var site = await session.Query<ContentTypeDefinition>().SingleAsync(d => d.Name == "site", Ct);
        edit(site);
        session.Store(site);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<int> AuditCountAsync(string action, string slug)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Query<AuditEvent>().CountAsync(e => e.Action == action && e.TenantSlug == slug, Ct);
    }

    private async Task StoreSecondPublishedSiteAsync(string slug, string mode)
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(slug);
        var second = new Content
        {
            Id = Guid.NewGuid(), ContentType = "site", Status = ContentStatus.Published, Sensitivity = SensitivityLevel.Public,
            Data = new Dictionary<string, object> { ["Name"] = "Second", ["Mode"] = mode },
        };
        session.Store(second);
        await session.SaveChangesAsync(Ct);
        _secondEntry = second.Id;
    }

    private Guid _secondEntry;

    private static readonly Lock HookGate = new();
    private static WebApplicationFactory<Program>? _hookHost;

    /// <summary>One host carrying a hook on the site type, which refuses a mode of Holding. The fixture disposes it.</summary>
    private WebApplicationFactory<Program> HookHost()
    {
        lock (HookGate)
        {
            return _hookHost ??= _fixture.WithWebHostBuilder(builder => builder.ConfigureServices(
                services => services.AddScoped<IContentLifecycleHook, HoldingRefusedHook>()));
        }
    }

    private const string HookRefusal = "Holding is refused by a hook on the site type.";

    private sealed class HoldingRefusedHook : IContentLifecycleHook
    {
        public string ContentType => "site";

        public Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(
                context.Data.TryGetValue("Mode", out var mode) && string.Equals(mode?.ToString(), "Holding", StringComparison.Ordinal)
                    ? [HookRefusal]
                    : []);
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
        await AssertEraseLockFreeAsync(b);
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

    [Theory]
    [InlineData("Maintenance")]
    [InlineData("live")]
    [InlineData("")]
    public async Task An_invalid_mode_is_refused_with_the_request_validators_own_message(string mode)
    {
        var (b, _) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();

        var response = await PutModeAsync(admin, b, mode);

        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("Mode is one of: Live, Holding, Private.");
    }

    [Fact]
    public async Task A_save_rule_on_the_site_type_refuses_the_mode_write_as_it_refuses_a_content_write()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        await EditSiteTypeAsync(b, site => site.Rules =
        [
            new RuleDefinition
            {
                Name = "not-private", When = RuleWhen.Save, Message = "Private is held back by a rule.",
                All = [new RuleCondition { Kind = "field", Field = "Mode", Op = "ne", Value = "Private" }],
            },
        ]);
        var admin = await PlatformAdminAsync();
        var tenantAdmin = await TenantProfileSeed.AdminInAsync(_fixture, b, Ct);

        var viaContent = await tenantAdmin.PutAsJsonAsync($"/api/contents/{entryB}",
            new { id = entryB, data = new Dictionary<string, object> { ["Name"] = $"Site of {b}", ["Mode"] = "Private" } }, Ct);
        var viaRoute = await PutModeAsync(admin, b, "Private");

        viaContent.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, await viaContent.Content.ReadAsStringAsync(Ct));
        viaRoute.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, await viaRoute.Content.ReadAsStringAsync(Ct));
        using var content = JsonDocument.Parse(await viaContent.Content.ReadAsStringAsync(Ct));
        using var route = JsonDocument.Parse(await viaRoute.Content.ReadAsStringAsync(Ct));
        route.RootElement.GetProperty("errors")[0].GetProperty("name").GetString()
            .Should().Be(content.RootElement.GetProperty("errors")[0].GetProperty("name").GetString());
        route.RootElement.GetProperty("errors")[0].GetProperty("reason").GetString()
            .Should().Be("Private is held back by a rule.");
        (await StoredModeAsync(b, entryB)).Should().Be("Live");

        (await PutModeAsync(admin, b, "Holding")).StatusCode.Should().Be(HttpStatusCode.OK, "the rule refuses Private only");
    }

    [Fact]
    public async Task A_before_save_hook_on_the_site_type_refuses_the_mode_write()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();
        var hooked = HookHost().CreateClient();
        hooked.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        hooked.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());

        var refused = await PutModeAsync(hooked, b, "Holding");

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync(Ct));
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain(HookRefusal);
        (await StoredModeAsync(b, entryB)).Should().Be("Live");
        (await PutModeAsync(hooked, b, "Private")).StatusCode.Should().Be(HttpStatusCode.OK, "the hook refuses Holding only");
    }

    [Fact]
    public async Task A_caller_who_may_not_see_the_Mode_field_cannot_set_it()
    {
        var account = await AccountAsync();
        var (inAccount, entry) = await TenantWithSiteAsync("Live", t => t.AccountId = account);
        await EditSiteTypeAsync(inAccount, site => site.Fields.Single(f => f.Name == "Mode").Sensitivity = SensitivityLevel.Sensitive);
        var manager = await ManagerOfAsync(account);

        var response = await PutModeAsync(manager, inAccount, "Private");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync(Ct));
        (await StoredModeAsync(inAccount, entry)).Should().Be("Live");
        (await PutModeAsync(await PlatformAdminAsync(), inAccount, "Private")).StatusCode
            .Should().Be(HttpStatusCode.OK, "a platform admin sees every field");
    }

    [Fact]
    public async Task With_two_published_site_entries_a_write_is_refused_with_409_and_the_read_says_so()
    {
        var (b, firstEntry) = await TenantWithSiteAsync("Live");
        await StoreSecondPublishedSiteAsync(b, "Private");
        var admin = await PlatformAdminAsync();

        var read = await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct);
        var write = await PutModeAsync(admin, b, "Live");

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await read.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("multiplePublished").GetBoolean().Should().BeTrue();
        body.GetProperty("mode").GetString().Should().Be("Private", "delivery fails closed on the Private entry");
        body.GetProperty("entryId").GetGuid().Should().Be(_secondEntry);
        read.Headers.ETag.Should().BeNull("a write is refused until one entry is left");
        write.StatusCode.Should().Be(HttpStatusCode.Conflict, await write.Content.ReadAsStringAsync(Ct));
        (await write.Content.ReadAsStringAsync(Ct)).Should().Contain("more than one published site entry");
        (await StoredModeAsync(b, firstEntry)).Should().Be("Live");
        await AssertEraseLockFreeAsync(b);
    }

    [Fact]
    public async Task Setting_the_mode_the_entry_already_has_answers_the_current_etag_and_writes_nothing()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();
        var etag = (await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct)).Headers.ETag!.Tag;
        var version = await StreamVersionAsync(b, entryB);

        var response = await PutModeAsync(admin, b, "Live");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        response.Headers.ETag?.Tag.Should().Be(etag, "nothing moved");
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("mode").GetString().Should().Be("Live");
        (await StreamVersionAsync(b, entryB)).Should().Be(version, "no event was appended");
        (await AuditCountAsync("tenant.site_mode_changed", b)).Should().Be(0, "nothing changed to record");
    }

    [Fact]
    public async Task A_mode_write_answers_the_new_etag_in_the_header()
    {
        var (b, _) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();
        var before = (await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct)).Headers.ETag!.Tag;

        var response = await PutModeAsync(admin, b, "Private", before);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var returned = response.Headers.ETag?.Tag;
        returned.Should().NotBeNullOrEmpty().And.NotBe(before);
        (await admin.GetAsync($"/api/tenants/{b}/site-mode", Ct)).Headers.ETag!.Tag.Should().Be(returned);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    public async Task The_default_tenant_has_no_site_mode_here_and_is_told_where_it_lives(string method)
    {
        var admin = await PlatformAdminAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), "/api/tenants/default/site-mode");
        if (method == "PUT")
            request.Content = JsonContent.Create(new { mode = "Live" });

        var response = await admin.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("/api/contents");
    }

    [Fact]
    public async Task A_write_with_no_If_Match_is_refused_when_the_entry_moved_after_its_version_was_read()
    {
        var (b, entryB) = await TenantWithSiteAsync("Live");
        var admin = await PlatformAdminAsync();
        using var scope = _fixture.Services.CreateScopeForTenant(b);
        var provider = scope.ServiceProvider;
        var session = provider.GetRequiredService<IDocumentSession>();
        var found = (await SiteEntries.FindAsync(session, Ct)).Entry!;
        var versionAtLoad = await ContentUpdateCommit.VersionOfAsync(session, found, Ct);
        var entry = (await session.LoadAsync<Content>(found.Id, Ct))!;

        // Another writer commits after this one read the data and before it commits.
        (await PutModeAsync(admin, b, "Holding")).StatusCode.Should().Be(HttpStatusCode.OK);

        var committed = await ContentUpdateCommit.CommitAsync(
            session, provider.GetRequiredService<IContentWriter>(), provider.GetRequiredService<IContentSourcingPolicy>(),
            provider.GetRequiredService<IConfiguration>(), NullLogger.Instance, entry,
            [new barakoCMS.Events.ContentUpdated(entry.Id, SiteEntries.WithMode(entry, "Private"), Guid.NewGuid(), string.Empty, DateTime.UtcNow)],
            0, null, Ct, versionAtLoad);

        committed.Refusal.Should().NotBeNull("the write was bound to the version read before the data");
        committed.Refusal!.Status.Should().Be(412);
        (await StoredModeAsync(b, entryB)).Should().Be("Holding", "the other writer's change was not overwritten");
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

    [Fact]
    public async Task A_sender_write_is_recorded_in_the_named_tenants_audit_log()
    {
        var a = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var b = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();

        (await admin.PutAsJsonAsync($"/api/tenants/{b}/email", new { fromAddress = "hello@tenant-b.example" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await AuditCountAsync("settings.email.tenant.changed", b)).Should().Be(1);
        (await AuditCountAsync("settings.email.tenant.changed", a)).Should().Be(0);
    }

    // An erase of the tenant

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    /// <summary>Changes the stored tenant row, as an erase that started or finished leaves it.</summary>
    private async Task ChangeTenantAsync(string slug, Action<Tenant> change)
    {
        await using var session = Store.LightweightSession();
        var tenant = await session.Query<Tenant>().SingleAsync(t => t.Slug == slug, Ct);
        change(tenant);
        session.Store(tenant);
        await session.SaveChangesAsync(Ct);
    }

    /// <summary>The erase lock is free again, so a refusal or a thrown answer did not leave the guard's lease held.</summary>
    private async Task AssertEraseLockFreeAsync(string slug)
    {
        await using var lease = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct);
        lease.Should().NotBeNull("the route released the erase lock when it answered");
    }

    private static void StartErase(Tenant tenant) =>
        tenant.Erasure = new TenantErasure { StartedBy = Guid.NewGuid() };

    private static void FinishErase(Tenant tenant)
    {
        tenant.Status = TenantStatus.Erased;
        tenant.Erasure = new TenantErasure { StartedBy = Guid.NewGuid(), CompletedAt = DateTime.UtcNow };
    }

    private async Task AssertSiteModeUntouchedAsync(string slug, Guid entry, long version)
    {
        (await StoredModeAsync(slug, entry)).Should().Be("Live");
        (await StreamVersionAsync(slug, entry)).Should().Be(version, "nothing was appended to the entry");
        (await AuditCountAsync("tenant.site_mode_changed", slug)).Should().Be(0);
    }

    private async Task AssertNoSenderWrittenAsync(string slug)
    {
        (await EmailRowAsync(slug)).Should().BeNull("the refused write stored no mail row");
        (await AuditCountAsync("settings.email.tenant.changed", slug)).Should().Be(0);
    }

    // ManagedTenants carries the erased 404 for every route. The guard's own Erased branch is the race where
    // an erase finishes between the lookup and the re-read, and no test reaches it.

    [Fact]
    public async Task A_mode_read_for_an_erased_tenant_answers_404_with_no_data()
    {
        var (slug, entry) = await TenantWithSiteAsync("Live");
        await ChangeTenantAsync(slug, FinishErase);

        var response = await (await PlatformAdminAsync()).GetAsync($"/api/tenants/{slug}/site-mode", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain(entry.ToString()).And.NotContain("Live");
    }

    [Fact]
    public async Task A_sender_read_for_an_erased_tenant_answers_404_with_no_data()
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct, FinishErase);

        var response = await (await PlatformAdminAsync()).GetAsync($"/api/tenants/{slug}/email", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var body = await response.Content.ReadAsStringAsync(Ct);
        body.Should().NotContain("apiKeySet").And.NotContain("fromAddress");
    }

    [Fact]
    public async Task A_mode_write_is_refused_with_409_while_the_tenants_erase_lock_is_held()
    {
        var (slug, entry) = await TenantWithSiteAsync("Live");
        var version = await StreamVersionAsync(slug, entry);
        var admin = await PlatformAdminAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct))
        {
            held.Should().NotBeNull();
            var response = await PutModeAsync(admin, slug, "Private");

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("erase of this tenant is running");
            await AssertSiteModeUntouchedAsync(slug, entry, version);
        }

        (await PutModeAsync(admin, slug, "Private")).StatusCode.Should().Be(HttpStatusCode.OK, "the lock is free once the erase is done");
    }

    [Fact]
    public async Task A_mode_write_is_refused_with_409_for_a_tenant_whose_erase_has_started()
    {
        var (slug, entry) = await TenantWithSiteAsync("Live");
        var version = await StreamVersionAsync(slug, entry);
        await ChangeTenantAsync(slug, StartErase);

        var response = await PutModeAsync(await PlatformAdminAsync(), slug, "Private");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("being erased");
        await AssertSiteModeUntouchedAsync(slug, entry, version);
        await AssertEraseLockFreeAsync(slug);
    }

    [Fact]
    public async Task A_mode_write_for_an_erased_tenant_answers_404_and_writes_nothing()
    {
        var (slug, entry) = await TenantWithSiteAsync("Live");
        var version = await StreamVersionAsync(slug, entry);
        await ChangeTenantAsync(slug, FinishErase);

        var response = await PutModeAsync(await PlatformAdminAsync(), slug, "Private");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertSiteModeUntouchedAsync(slug, entry, version);
    }

    [Fact]
    public async Task A_sender_write_is_refused_with_409_while_the_tenants_erase_lock_is_held()
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct);
        var admin = await PlatformAdminAsync();

        await using (var held = await AdvisoryLease.AcquireAsync(Store, TenantEraser.LockKey(slug), Ct))
        {
            held.Should().NotBeNull();
            var response = await admin.PutAsJsonAsync($"/api/tenants/{slug}/email", new { fromAddress = "hello@tenant.example" }, Ct);

            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("erase of this tenant is running");
            await AssertNoSenderWrittenAsync(slug);
        }

        (await admin.PutAsJsonAsync($"/api/tenants/{slug}/email", new { fromAddress = "hello@tenant.example" }, Ct))
            .StatusCode.Should().Be(HttpStatusCode.OK, "the lock is free once the erase is done");
    }

    [Fact]
    public async Task A_sender_write_is_refused_with_409_for_a_tenant_whose_erase_has_started()
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct, StartErase);

        var response = await (await PlatformAdminAsync())
            .PutAsJsonAsync($"/api/tenants/{slug}/email", new { fromAddress = "hello@tenant.example" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("being erased");
        await AssertNoSenderWrittenAsync(slug);
        await AssertEraseLockFreeAsync(slug);
    }

    [Fact]
    public async Task A_sender_write_for_an_erased_tenant_answers_404_and_writes_nothing()
    {
        var slug = await TenantProfileSeed.TenantAsync(_fixture, Ct, FinishErase);

        var response = await (await PlatformAdminAsync())
            .PutAsJsonAsync($"/api/tenants/{slug}/email", new { fromAddress = "hello@tenant.example" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertNoSenderWrittenAsync(slug);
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
    public async Task A_handle_no_tenant_can_have_is_refused_with_400(string method, string route)
    {
        var admin = await PlatformAdminAsync();
        var request = new HttpRequestMessage(new HttpMethod(method), $"/api/tenants/NOT_A_SLUG/{route}");
        if (method == "PUT")
            request.Content = JsonContent.Create(route == "email" ? (object)new { fromAddress = "t@x.example" } : new { mode = "Live" });

        var response = await admin.SendAsync(request, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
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
        (await manager.GetAsync($"/api/tenants/{inTheirs}/email", Ct)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await StoredModeAsync(inMine, entryMine)).Should().Be("Holding");
        (await StoredModeAsync(inTheirs, entryTheirs)).Should().Be("Live");
        (await EmailRowAsync(inTheirs)).Should().BeNull();
    }
}
