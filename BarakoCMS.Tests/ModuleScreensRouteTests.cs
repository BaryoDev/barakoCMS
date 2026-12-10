using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using barakoCMS.Core.Validation;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.FeatureFlags;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// GET /api/modules/screens: the module screens any signed-in caller may see, decided by the same
/// class the module list asks.
/// </summary>
/// <remarks>
/// One derived host holds the probe modules and the real Feature Flags module, so a test names the
/// modules it reads rather than counting every module the host has.
/// </remarks>
[Collection("Integration1")]
public class ModuleScreensRouteTests
{
    private const string Route = "/api/modules/screens";
    private const string Zulu = "Zulu Probe Module";
    private const string Bravo = "bravo probe module";
    private const string Hidden = "Hidden Probe Module";
    private const string Wide = "Wide Probe Module";
    private const string Off = "Off Probe Module";
    private const string Bare = "Bare Probe Module";
    private const string ViewScreens = "view_route_screens";
    private const string ManageScreens = "manage_route_screens";

    private static readonly Lock Gate = new();
    private static WebApplicationFactory<Program>? _host;
    private static int _ip;

    private readonly IntegrationTestFixture _factory;
    private readonly ModuleCallers _callers;

    public ModuleScreensRouteTests(IntegrationTestFixture factory)
    {
        _factory = factory;
        _callers = new ModuleCallers(factory);
    }

    private static ModuleScreen ListScreen(string slug, string capability, int order = 0, bool wide = false) =>
        new(ModuleScreenKind.List, slug, slug, capability)
        {
            ContentType = "probe-report",
            Fields = [new ModuleScreenField("Title", "string")],
            Order = order,
            DeploymentWide = wide,
        };

    private WebApplicationFactory<Program> Host()
    {
        lock (Gate)
        {
            return _host ??= _factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services =>
                {
                    var flags = new FeatureFlagsModule();
                    var real = ModuleCatalogue.Of([flags], [flags], _ => { }, FieldTypeRegistry.CanonicalName);
                    services.AddSingleton(new ModuleCatalogue(
                    [
                        // Declared out of order, and with a lower case name, so a sort that is not
                        // ordinal puts "bravo" before "Zulu" and gives itself away.
                        new ModuleCatalogueEntry(Zulu, ModuleContract.Version, Enabled: true)
                        {
                            Glyph = "flag",
                            ConsoleRoutePrefix = "/api/zulu",
                            Screens =
                            [
                                ListScreen("reports", ViewScreens, order: 2),
                                new ModuleScreen(ModuleScreenKind.Detail, "audit", "Audit", ManageScreens)
                                {
                                    ContentType = "probe-report", Fields = [new ModuleScreenField("Title", "string")], Order = 1,
                                },
                                new ModuleScreen(ModuleScreenKind.Form, "settle", "Settle", ManageScreens)
                                {
                                    Fields = [new ModuleScreenField("Note", "text")],
                                    Actions = [new ModuleScreenAction("settle", "Settle now", "POST", "/api/zulu/settle/{id}")],
                                    Order = 5,
                                },
                            ],
                        },
                        new ModuleCatalogueEntry(Bravo, 0, Enabled: true)
                        {
                            Screens = [ListScreen("notes", ViewScreens)],
                        },
                        new ModuleCatalogueEntry(Hidden, 0, Enabled: true)
                        {
                            ConsoleRoutePrefix = "/api/hidden",
                            Screens = [ListScreen("secret-board", ManageScreens)],
                        },
                        new ModuleCatalogueEntry(Wide, 0, Enabled: true)
                        {
                            ConsoleRoutePrefix = "/api/wide",
                            Screens = [ListScreen("local", ViewScreens), ListScreen("wide", ViewScreens, order: 1, wide: true)],
                        },
                        new ModuleCatalogueEntry(Off, 0, Enabled: false)
                        {
                            ConsoleRoutePrefix = "/api/off",
                            Screens = [ListScreen("off-board", ViewScreens)],
                        },
                        new ModuleCatalogueEntry(Bare, 0, Enabled: true),
                        .. real.Entries,
                    ]));
                }));
        }
    }

    private static string NextIp()
    {
        var n = Interlocked.Increment(ref _ip);
        return $"10.93.{n / 250 % 250}.{n % 250 + 1}";
    }

    private async Task<HttpClient> ViewerAsync() => await _callers.WithCapabilitiesAsync(Host(), ViewScreens);

    private async Task<HttpClient> ManagerAsync() => await _callers.WithCapabilitiesAsync(Host(), ViewScreens, ManageScreens);

    private static async Task<IReadOnlyList<JsonElement>> ItemsAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToArray();
    }

    private static JsonElement Item(IReadOnlyList<JsonElement> items, string module) =>
        items.Single(i => i.GetProperty("name").GetString() == module);

    private static string[] Slugs(JsonElement item) =>
        item.GetProperty("screens").EnumerateArray().Select(s => s.GetProperty("slug").GetString()!).ToArray();

    private static string[] Names(IReadOnlyList<JsonElement> items) =>
        items.Select(i => i.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task An_anonymous_caller_is_refused_with_401()
    {
        var anonymous = await Host().CreateClient().GetAsync(Route, TestContext.Current.CancellationToken);
        var signedIn = await (await ViewerAsync()).GetAsync(Route, TestContext.Current.CancellationToken);

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        signedIn.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the same route answers a signed-in caller");
    }

    [Fact]
    public async Task A_caller_who_may_not_list_modules_but_holds_a_screen_capability_gets_that_screen()
    {
        var client = await ViewerAsync();

        var response = await client.GetAsync(Route, TestContext.Current.CancellationToken);
        var list = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        var items = await ItemsAsync(response);
        items.Should().NotBeEmpty();
        Slugs(Item(items, Zulu)).Should().Equal("reports");
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the gate on the module list is not lowered");
    }

    [Fact]
    public async Task A_signed_in_caller_who_holds_no_screen_capability_gets_an_empty_page_not_an_error()
    {
        var client = await _callers.WithCapabilitiesAsync(Host());

        var response = await client.GetAsync(Route, TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        document.RootElement.GetProperty("items").GetArrayLength().Should().Be(0);
        document.RootElement.GetProperty("totalItems").GetInt32().Should().Be(0);
    }

    public static TheoryData<string> CallerKinds() => ["admin", "viewer", "manager", "tenant member", "none"];

    [Theory]
    [MemberData(nameof(CallerKinds))]
    public async Task The_module_list_and_the_screens_route_agree_on_the_slugs_and_order_every_caller_sees(string kind)
    {
        var client = await CallerOfKindAsync(kind);

        var listed = await ItemsAsync(await client.GetAsync("/api/modules", TestContext.Current.CancellationToken));
        var routed = await ItemsAsync(await client.GetAsync(Route, TestContext.Current.CancellationToken));

        listed.Should().NotBeEmpty("the list answers every module this host has, with or without screens");
        var withScreens = listed.Where(m => m.GetProperty("screens").GetArrayLength() > 0).ToArray();
        if (kind == "none")
        {
            withScreens.Should().BeEmpty();
        }
        else
        {
            withScreens.Should().NotBeEmpty("a caller who holds a screen capability sees a screen, or the comparison is empty");
        }

        Names(routed).Should().Equal(Names(withScreens).Order(StringComparer.Ordinal));
        foreach (var module in withScreens)
        {
            var name = module.GetProperty("name").GetString()!;
            Item(routed, name).GetProperty("screens").GetRawText().Should().Be(
                module.GetProperty("screens").GetRawText(), $"'{name}' lists the same screens on both routes, order values included");
        }
    }

    private async Task<HttpClient> CallerOfKindAsync(string kind) => kind switch
    {
        "admin" => await _callers.WithRolesAsync(Host(), "SuperAdmin", "Admin"),
        "viewer" => await _callers.WithCapabilitiesAsync(Host(), SystemCapabilities.ViewModules, ViewScreens),
        "manager" => await _callers.WithCapabilitiesAsync(Host(), SystemCapabilities.ViewModules, ViewScreens, ManageScreens),
        "tenant member" => await MemberOfTenantAsync(await TenantAsync(), "Admin", SystemCapabilities.ViewModules, ViewScreens, ManageScreens),
        _ => await _callers.WithCapabilitiesAsync(Host(), SystemCapabilities.ViewModules),
    };

    [Fact]
    public async Task A_deployment_wide_screen_is_hidden_from_a_caller_who_holds_the_capability_only_through_a_tenant_membership()
    {
        var member = await MemberOfTenantAsync(await TenantAsync(), "tenant-probe", ViewScreens);
        var global = await ViewerAsync();

        var memberItems = await ItemsAsync(await member.GetAsync(Route, TestContext.Current.CancellationToken));
        var globalItems = await ItemsAsync(await global.GetAsync(Route, TestContext.Current.CancellationToken));

        Slugs(Item(globalItems, Wide)).Should().Equal("local", "wide");
        Slugs(Item(memberItems, Wide)).Should().Equal("local");
    }

    [Fact]
    public async Task A_module_whose_screens_are_all_hidden_from_the_caller_is_absent_and_its_name_is_not_in_the_body()
    {
        var viewer = await ViewerAsync();
        var manager = await ManagerAsync();

        var response = await viewer.GetAsync(Route, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();

        items.Should().NotBeEmpty();
        Names(items.Select(i => i.Clone()).ToArray()).Should().NotContain(Hidden);
        body.Should().NotContain(Hidden).And.NotContain("secret-board").And.NotContain("/api/hidden").And.NotContain(ManageScreens);
        Names(await ItemsAsync(await manager.GetAsync(Route, TestContext.Current.CancellationToken)))
            .Should().Contain(Hidden, "the control: a caller who holds the capability does see it");
    }

    [Fact]
    public async Task A_disabled_module_and_a_module_with_no_screens_are_absent()
    {
        var body = await (await (await ManagerAsync()).GetAsync(Route, TestContext.Current.CancellationToken))
            .Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var names = Names(document.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToArray());

        names.Should().Contain(Zulu, "the answer is not empty");
        names.Should().NotContain([Off, Bare]);
        body.Should().NotContain(Off).And.NotContain("off-board").And.NotContain(Bare);
    }

    [Fact]
    public async Task Order_is_renumbered_0_to_n_minus_1_among_the_screens_the_caller_sees()
    {
        var viewer = await ViewerAsync();
        var manager = await ManagerAsync();

        var viewerScreens = Item(await ItemsAsync(await viewer.GetAsync(Route, TestContext.Current.CancellationToken)), Zulu).GetProperty("screens").EnumerateArray().ToArray();
        var managerScreens = Item(await ItemsAsync(await manager.GetAsync(Route, TestContext.Current.CancellationToken)), Zulu).GetProperty("screens").EnumerateArray().ToArray();

        viewerScreens.Should().ContainSingle();
        viewerScreens[0].GetProperty("order").GetInt32().Should().Be(0, "it was declared 2, and the screens before it are not the viewer's to know about");
        managerScreens.Select(s => s.GetProperty("slug").GetString()).Should().Equal("audit", "reports", "settle");
        managerScreens.Select(s => s.GetProperty("order").GetInt32()).Should().Equal(0, 1, 2);
    }

    [Fact]
    public async Task An_item_carries_only_name_glyph_route_prefix_and_screens()
    {
        var response = await (await ManagerAsync()).GetAsync(Route, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var items = document.RootElement.GetProperty("items").EnumerateArray().ToArray();

        items.Should().NotBeEmpty();
        foreach (var item in items)
        {
            item.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["name", "glyph", "consoleRoutePrefix", "screens"]);
        }

        var zulu = items.Single(i => i.GetProperty("name").GetString() == Zulu);
        zulu.GetProperty("glyph").GetString().Should().Be("flag");
        zulu.GetProperty("consoleRoutePrefix").GetString().Should().Be("/api/zulu");
        items.Single(i => i.GetProperty("name").GetString() == Bravo).GetProperty("glyph").ValueKind.Should().Be(JsonValueKind.Null);
        foreach (var name in new[] { "contractVersion", "packageId", "schemaState", "cards", "capability" })
        {
            body.Should().NotContain($"\"{name}\"");
        }
    }

    [Fact]
    public async Task Modules_come_back_sorted_by_name_and_the_page_size_defaults_to_the_largest()
    {
        var response = await (await ManagerAsync()).GetAsync(Route, TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var names = Names(document.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToArray());
        names.Should().Equal([Hidden, Wide, Zulu, Bravo], "ordinal: the upper case names come before the lower case one, whatever order the host recorded them in");
        document.RootElement.GetProperty("pageSize").GetInt32().Should().Be(PaginatedRequest.MaxPageSize);
    }

    [Fact]
    public async Task The_route_pages_like_the_other_lists()
    {
        var client = await ManagerAsync();

        var first = await client.GetAsync($"{Route}?page=1&pageSize=1", TestContext.Current.CancellationToken);
        var second = await client.GetAsync($"{Route}?page=2&pageSize=1", TestContext.Current.CancellationToken);

        var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        firstBody.GetProperty("items").GetArrayLength().Should().Be(1);
        secondBody.GetProperty("items").GetArrayLength().Should().Be(1);
        secondBody.GetProperty("items")[0].GetProperty("name").GetString()
            .Should().NotBe(firstBody.GetProperty("items")[0].GetProperty("name").GetString());
        secondBody.GetProperty("totalItems").GetInt32().Should().Be(firstBody.GetProperty("totalItems").GetInt32()).And.BeGreaterThan(1);
        firstBody.GetProperty("hasNextPage").GetBoolean().Should().BeTrue();
        secondBody.GetProperty("hasPreviousPage").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task The_answer_is_sent_no_store_whatever_the_status()
    {
        var served = await (await ViewerAsync()).GetAsync(Route, TestContext.Current.CancellationToken);
        var refused = await Host().CreateClient().GetAsync(Route, TestContext.Current.CancellationToken);

        served.StatusCode.Should().Be(HttpStatusCode.OK);
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        foreach (var response in new[] { served, refused })
        {
            response.Headers.CacheControl.Should().NotBeNull();
            response.Headers.CacheControl!.NoStore.Should().BeTrue($"the {(int)response.StatusCode} answer is not stored");
        }
    }

    [Fact]
    public async Task A_sort_order_that_is_given_is_ignored_and_the_modules_stay_sorted_by_name()
    {
        var client = await ManagerAsync();

        var plain = await ItemsAsync(await client.GetAsync(Route, TestContext.Current.CancellationToken));
        var desc = await ItemsAsync(await client.GetAsync($"{Route}?sortOrder=desc", TestContext.Current.CancellationToken));

        plain.Should().HaveCountGreaterThan(1);
        Names(desc).Should().Equal(Names(plain));
        Names(desc).Should().Equal([Hidden, Wide, Zulu, Bravo]);
    }

    [Fact]
    public async Task A_visible_module_with_no_route_prefix_is_listed_with_a_null_prefix()
    {
        var items = await ItemsAsync(await (await ViewerAsync()).GetAsync(Route, TestContext.Current.CancellationToken));

        var bravo = Item(items, Bravo);
        bravo.GetProperty("consoleRoutePrefix").ValueKind.Should().Be(JsonValueKind.Null);
        Slugs(bravo).Should().Equal("notes");
        Item(items, Zulu).GetProperty("consoleRoutePrefix").GetString().Should().Be("/api/zulu", "the control: a module that declares one still reports it");
    }

    [Fact]
    public async Task A_page_past_the_end_answers_200_with_no_items_and_the_same_total()
    {
        var client = await ManagerAsync();

        var first = JsonDocument.Parse(await (await client.GetAsync(Route, TestContext.Current.CancellationToken)).Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        var past = await client.GetAsync($"{Route}?page=50", TestContext.Current.CancellationToken);

        past.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = JsonDocument.Parse(await past.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        first.GetProperty("totalItems").GetInt32().Should().BeGreaterThan(0);
        body.GetProperty("items").GetArrayLength().Should().Be(0);
        body.GetProperty("totalItems").GetInt32().Should().Be(first.GetProperty("totalItems").GetInt32());
        body.GetProperty("hasNextPage").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_token_that_still_has_to_enroll_in_MFA_is_refused()
    {
        var (userId, roleName) = await _callers.UserWithCapabilitiesAsync(ViewScreens);
        var enrolling = Host().CreateClient();
        enrolling.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: [roleName], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { [MfaEnrollment.Claim] = "required" }));
        var control = _callers.ClientOf(Host(), userId, roleName);

        var refused = await enrolling.GetAsync(Route, TestContext.Current.CancellationToken);
        var served = await control.GetAsync(Route, TestContext.Current.CancellationToken);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refused.Headers.Contains(MfaEnrollment.Header).Should().BeTrue();
        served.StatusCode.Should().Be(HttpStatusCode.OK, "the control: the same person with a full token is served");
    }

    [Fact]
    public async Task An_API_key_is_refused_with_403_and_so_is_a_read_only_key()
    {
        var (userId, _) = await _callers.UserWithCapabilitiesAsync(SystemCapabilities.ViewModules, ViewScreens);
        var full = await KeyClientAsync(userId, readOnly: false);
        var readOnly = await KeyClientAsync(userId, readOnly: true);

        foreach (var (name, client) in new[] { ("a full key", full), ("a read-only key", readOnly) })
        {
            (await client.GetAsync("/api/modules", TestContext.Current.CancellationToken)).StatusCode
                .Should().Be(HttpStatusCode.OK, $"the control: {name} reads the module list it holds the capability scope for");

            var response = await client.GetAsync(Route, TestContext.Current.CancellationToken);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
            (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .Should().Contain("API keys are limited to the content API");
        }
    }

    private async Task<HttpClient> KeyClientAsync(Guid userId, bool readOnly)
    {
        var secret = (readOnly ? ApiKeyService.ReadOnlyPrefix : ApiKeyService.Prefix) + Guid.NewGuid().ToString("N");
        using (var scope = _factory.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new ApiKey
            {
                Id = Guid.NewGuid(),
                Name = "screens route",
                KeyHash = ApiKeyService.Hash(secret),
                Prefix = secret[..12],
                UserId = userId,
                TenantSlug = Tenant.DefaultSlug,
                Scopes = ["content:read", "cap:view_modules"],
                ReadOnly = readOnly,
            });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var client = Host().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    [Fact]
    public async Task A_caller_sees_screens_by_the_capabilities_of_their_own_tenant()
    {
        var home = await TenantAsync();
        var away = await TenantAsync();
        var userId = Guid.NewGuid();
        await using (var session = _factory.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var holds = new Role { Id = Guid.NewGuid(), Name = $"route-holds-{Guid.NewGuid():n}", TenantSlug = home, SystemCapabilities = [ViewScreens] };
            var lacks = new Role { Id = Guid.NewGuid(), Name = $"route-lacks-{Guid.NewGuid():n}", TenantSlug = away, SystemCapabilities = [SystemCapabilities.ViewModules] };
            session.Store(holds, lacks);
            session.Store(new User { Id = userId, Username = $"route-{userId:n}", Email = $"route-{userId:n}@example.com" });
            session.Store(new Membership { Id = Guid.NewGuid(), UserId = userId, TenantSlug = home, Status = MembershipStatus.Active, RoleIds = [holds.Id] });
            session.Store(new Membership { Id = Guid.NewGuid(), UserId = userId, TenantSlug = away, Status = MembershipStatus.Active, RoleIds = [lacks.Id] });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var inHome = await ItemsAsync(await TenantClient(userId, home).GetAsync(Route, TestContext.Current.CancellationToken));
        var inAway = await ItemsAsync(await TenantClient(userId, away).GetAsync(Route, TestContext.Current.CancellationToken));

        Slugs(Item(inHome, Zulu)).Should().Equal("reports");
        inAway.Should().BeEmpty("the same person holds nothing the screens name in the other tenant");
    }

    private async Task<string> TenantAsync()
    {
        var slug = $"route-{Guid.NewGuid():n}"[..18];
        await using var session = _factory.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = TenantStatus.Active });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return slug;
    }

    /// <summary>A person with no global role who holds these capabilities only through a membership of the tenant.</summary>
    private async Task<HttpClient> MemberOfTenantAsync(string tenant, string tokenRole, params string[] capabilities)
    {
        var userId = Guid.NewGuid();
        await using (var session = _factory.Services.GetRequiredService<IDocumentStore>().LightweightSession())
        {
            var role = new Role { Id = Guid.NewGuid(), Name = $"route-member-{Guid.NewGuid():n}", TenantSlug = tenant, SystemCapabilities = [.. capabilities] };
            session.Store(role);
            session.Store(new User { Id = userId, Username = $"route-{userId:n}", Email = $"route-{userId:n}@example.com" });
            session.Store(new Membership { Id = Guid.NewGuid(), UserId = userId, TenantSlug = tenant, Status = MembershipStatus.Active, RoleIds = [role.Id] });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return TenantClient(userId, tenant, tokenRole);
    }

    private HttpClient TenantClient(Guid userId, string tenant, string tokenRole = "tenant-probe")
    {
        var client = Host().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.CreateToken(
            roles: [tokenRole], userId: userId.ToString(),
            additionalClaims: new Dictionary<string, string> { ["tenant"] = tenant, ["Username"] = $"route-{userId:n}" }));
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    [Fact]
    public async Task Feature_flags_shows_through_the_route_to_a_caller_who_manages_flags_without_view_modules()
    {
        var client = await _callers.WithCapabilitiesAsync(Host(), FeatureFlagCapabilities.ManageFeatureFlags);

        var items = await ItemsAsync(await client.GetAsync(Route, TestContext.Current.CancellationToken));
        var list = await client.GetAsync("/api/modules", TestContext.Current.CancellationToken);

        items.Should().NotBeEmpty();
        Names(items).Should().Equal(["FeatureFlags"], "no probe screen names this capability");
        Slugs(items[0]).Should().Equal("flags", "flag");
        items[0].GetProperty("consoleRoutePrefix").GetString().Should().Be("/api/feature-flags");
        list.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
