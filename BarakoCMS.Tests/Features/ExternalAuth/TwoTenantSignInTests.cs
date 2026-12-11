using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.ExternalAuth;
using BarakoCMS.Tests.Features.Auth;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.ExternalAuth;

/// <summary>
/// One person is a member of two tenants that offer different ways in (#854). Tenant A names Google
/// and passkeys. Tenant B names one generic OpenID Connect provider and nothing else. Every sign-in
/// is scoped to the tenant it is made in.
/// </summary>
/// <remarks>
/// One host serves the class, over real HTTP. Google is answered by <see cref="OAuthStubHandler"/>,
/// the OpenID Connect provider by <see cref="OidcStubProvider"/>, and the passkey by
/// <see cref="SoftwareAuthenticator"/>. Each test builds its own two tenants and its own person, so
/// nothing crosses between tests. Each refusal is read next to the same request succeeding in the
/// tenant that allows it, because a host that refused everything would pass every refusal alone.
///
/// A user is global and the email is unique, so "the same person in two tenants" is one user with a
/// membership in each. What stays separate per tenant is the membership and its role, the passkey,
/// the provider list and the session.
/// </remarks>
[Collection("Integration1")]
public class TwoTenantSignInTests
{
    private const string BaseUrl = "https://cms.test.example";
    private const string RpId = "cms.test.example";
    private const string Password = "Two-Tenant-Pw-1!";
    private const string OidcName = "stub";
    private const string StartPasskey = "/api/auth/passkeys/sign-in/start";
    private const string FinishPasskey = "/api/auth/passkeys/sign-in/finish";
    private const string ListPasskeys = "/api/auth/passkeys";
    private const string PasskeyRefused = "This tenant does not allow passkey sign-in.";
    private const string SessionRefused = "This session is not valid for this tenant.";

    private static readonly Lock Gate = new();
    private static WebApplicationFactory<Program>? _host;
    private static OAuthStubHandler? _google;
    private static OidcStubProvider? _oidc;
    private static int _ip;

    public TwoTenantSignInTests(IntegrationTestFixture fixture)
    {
        lock (Gate)
        {
            if (_host is null)
            {
                var google = new OAuthStubHandler();
                var oidc = new OidcStubProvider();
                _host = fixture.WithWebHostBuilder(b =>
                {
                    b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(Settings()));
                    b.ConfigureServices(s => s.AddSingleton<IHttpClientFactory>(new RoutedClientFactory(google, oidc)));
                });
                _google = google;
                _oidc = oidc;
            }
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Settings() => new()
    {
        { "App:BaseUrl", BaseUrl },
        { "Google:ClientId", "google-client" },
        { "Google:ClientSecret", "google-secret" },
        { $"Oidc:Providers:{OidcName}:Authority", OidcStubProvider.Authority },
        { $"Oidc:Providers:{OidcName}:ClientId", OidcStubProvider.ClientId },
        { $"Oidc:Providers:{OidcName}:ClientSecret", OidcStubProvider.ClientSecret },
        { $"Oidc:Providers:{OidcName}:DisplayName", "Stub ID" },
        { "GitHub:ClientId", "" },
        { "Facebook:AppId", "" },
        { "LinkedIn:ClientId", "" },
    };

    /// <summary>Google goes to the OAuth stub and the OpenID Connect provider's host to its own stub.</summary>
    private sealed class RoutedClientFactory(HttpMessageHandler google, HttpMessageHandler oidc) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Router(google, oidc), disposeHandler: true);

        private sealed class Router(HttpMessageHandler google, HttpMessageHandler oidc) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var toOidc = request.RequestUri?.ToString().StartsWith(OidcStubProvider.Authority, StringComparison.Ordinal) == true;
                return new HttpMessageInvoker(toOidc ? oidc : google, disposeHandler: false).SendAsync(request, ct);
            }
        }
    }

    private sealed record World(Guid UserId, string Email, string A, string B, Guid RoleA, Guid RoleB);

    /// <summary>
    /// One user, an active member of two tenants. A names social and passkey and lists Google. B names
    /// social and lists the OpenID Connect provider. Each has a role of its own.
    /// </summary>
    private async Task<World> NewWorldAsync()
    {
        var world = new World(
            Guid.NewGuid(), $"{TestNames.Slug("two")}@example.com", TestNames.Slug("tta"), TestNames.Slug("ttb"),
            Guid.NewGuid(), Guid.NewGuid());

        using var scope = _host!.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new User
        {
            Id = world.UserId, Username = $"tt-{world.UserId:N}", Email = world.Email, PasswordHash = PasswordHashing.Hash(Password),
        });
        session.Store(new Tenant
        {
            Id = Guid.NewGuid(), Slug = world.A, Name = world.A,
            SignIn = new TenantSignInPolicy { Methods = [TenantSignInPolicy.Social, TenantSignInPolicy.Passkey] },
        });
        session.Store(new Tenant
        {
            Id = Guid.NewGuid(), Slug = world.B, Name = world.B,
            SignIn = new TenantSignInPolicy { Methods = [TenantSignInPolicy.Social] },
        });
        session.Store(new ExternalProviderSettings { Id = world.A, Providers = [ExternalProviders.Google] });
        session.Store(new ExternalProviderSettings { Id = world.B, Providers = [ExternalProviders.OidcKey(OidcName)] });
        session.Store(new Role { Id = world.RoleA, Name = $"member-{Guid.NewGuid():N}"[..16], TenantSlug = world.A });
        session.Store(new Role { Id = world.RoleB, Name = $"member-{Guid.NewGuid():N}"[..16], TenantSlug = world.B });
        session.Store(new Membership { Id = Guid.NewGuid(), UserId = world.UserId, TenantSlug = world.A, Status = MembershipStatus.Active, RoleIds = [world.RoleA] });
        session.Store(new Membership { Id = Guid.NewGuid(), UserId = world.UserId, TenantSlug = world.B, Status = MembershipStatus.Active, RoleIds = [world.RoleB] });
        await session.SaveChangesAsync(Ct);
        return world;
    }

    private HttpClient Client(string? tenant = null, string? bearer = null)
    {
        var client = _host!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:8540:{Interlocked.Increment(ref _ip):x}::1");
        if (tenant is not null)
        {
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        }

        if (bearer is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return client;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    // ---- passkey ----

    /// <summary>Registers a passkey in tenant A, with the proof an account with a password gives.</summary>
    private async Task<SoftwareAuthenticator> RegisterPasskeyAsync(World world)
    {
        string token;
        using (var scope = _host!.Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<User>(world.UserId, Ct);
            var issued = await scope.ServiceProvider.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(user!, world.A, ct: Ct);
            issued.Allowed.Should().BeTrue("the person is an active member of tenant A");
            token = issued.Token;
        }

        var key = new SoftwareAuthenticator();
        using var client = Client(world.A, token);
        var started = await client.PostAsJsonAsync("/api/auth/passkeys/register/start", new { currentPassword = Password }, Ct);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(Ct));
        var options = (await BodyAsync(started)).GetProperty("options");

        var finished = await client.PostAsJsonAsync(
            "/api/auth/passkeys/register/finish", new { name = "laptop", credential = key.Create(options, BaseUrl, RpId) }, Ct);
        finished.StatusCode.Should().Be(HttpStatusCode.Created, await finished.Content.ReadAsStringAsync(Ct));
        return key;
    }

    private async Task<JsonElement> PasskeyOptionsAsync(string slug)
    {
        using var client = Client(slug);
        var started = await client.PostAsync(StartPasskey, null, Ct);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(Ct));
        return (await BodyAsync(started)).GetProperty("options");
    }

    private async Task<HttpResponseMessage> PasskeyFinishAsync(string slug, JsonElement credential)
    {
        using var client = Client(slug);
        return await client.PostAsJsonAsync(FinishPasskey, new { credential }, Ct);
    }

    private async Task<string> PasskeySessionAsync(string slug, SoftwareAuthenticator key)
    {
        var options = await PasskeyOptionsAsync(slug);
        var response = await PasskeyFinishAsync(slug, key.Get(options, BaseUrl, RpId, 1));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await BodyAsync(response)).GetProperty("token").GetString()!;
    }

    // ---- Google ----

    private async Task<HttpResponseMessage> GoogleCallbackAsync(string club, string subject, string email)
    {
        _google!.GoogleSub = subject;
        _google.GoogleEmail = email;
        _google.GoogleDomain = null;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/google/callback?code=good&state=s1");
        request.Headers.Add("Cookie", $"__Host-gg_state=s1; __Host-gg_club={club}");
        using var client = Client();
        return await client.SendAsync(request, Ct);
    }

    private async Task<HttpStatusCode> GoogleStartAsync(string club)
    {
        using var client = Client();
        return (await client.GetAsync($"/api/auth/google/start?club={club}", Ct)).StatusCode;
    }

    // ---- the OpenID Connect provider ----

    private async Task<HttpStatusCode> OidcStartStatusAsync(string club)
    {
        using var client = Client();
        return (await client.GetAsync($"/api/auth/oidc/{OidcName}/start?club={club}", Ct)).StatusCode;
    }

    /// <summary>Starts a flow for the club, has the stub provider vouch for the person, and comes back with the code.</summary>
    private async Task<HttpResponseMessage> OidcSignInAsync(string club, string subject, string email)
    {
        HttpResponseMessage started;
        using (var client = Client())
        {
            started = await client.GetAsync($"/api/auth/oidc/{OidcName}/start?club={club}", Ct);
        }

        started.StatusCode.Should().Be(HttpStatusCode.Redirect, "the tenant lists the provider, so the flow starts");
        var sent = System.Web.HttpUtility.ParseQueryString(started.Headers.Location!.Query);
        var prefix = $"__Host-oidc_{OidcName}=";
        var cookie = started.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(prefix, StringComparison.Ordinal)).Split(';')[0][prefix.Length..];

        var code = "code-" + Guid.NewGuid().ToString("N");
        _oidc!.Codes[code] = (OidcTestTokens.Rs256(_oidc.Key, OidcTestTokens.Claims(sent["nonce"]!, subject, email)), sent["code_challenge"]);
        return await OidcCallbackAsync(club, code, sent["state"]!, cookie);
    }

    private async Task<HttpResponseMessage> OidcCallbackAsync(string club, string code, string state, string? flowCookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/auth/oidc/{OidcName}/callback?code={code}&state={state}");
        request.Headers.Add("Cookie", $"__Host-oidc_{OidcName}={flowCookie}; __Host-oidc_{OidcName}_club={club}");
        using var client = Client();
        return await client.SendAsync(request, Ct);
    }

    // ---- reading a session ----

    private static string TokenOf(HttpResponseMessage redirect)
    {
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = redirect.Headers.Location!.ToString();
        location.Should().StartWith($"{BaseUrl}/auth/social#token=", "a sign-in that worked hands the console a session");
        return System.Web.HttpUtility.ParseQueryString(location.Split('#')[1])["token"]!;
    }

    private static JwtSecurityToken Jwt(string token) => new JwtSecurityTokenHandler().ReadJwtToken(token);

    private static void ShouldBeSessionOf(string token, World world, string tenant)
    {
        var jwt = Jwt(token);
        jwt.Claims.Should().Contain(c => c.Type == "tenant" && c.Value == tenant, "the token names the tenant it was signed in to");
        jwt.Claims.Should().Contain(c => c.Type == "UserId" && c.Value == world.UserId.ToString(), "it is the person's own account");
    }

    private async Task<HttpResponseMessage> PasskeyListAsync(string tenant, string token)
    {
        using var client = Client(tenant, token);
        return await client.GetAsync(ListPasskeys, Ct);
    }

    // ---- tests ----

    [Fact]
    public async Task In_tenant_A_the_passkey_and_the_Google_sign_ins_succeed_and_give_a_session_for_tenant_A()
    {
        var world = await NewWorldAsync();
        using var key = await RegisterPasskeyAsync(world);

        var passkeyToken = await PasskeySessionAsync(world.A, key);
        var googleToken = TokenOf(await GoogleCallbackAsync(world.A, TestNames.Slug("gsub"), world.Email));

        ShouldBeSessionOf(passkeyToken, world, world.A);
        ShouldBeSessionOf(googleToken, world, world.A);
    }

    [Fact]
    public async Task In_tenant_B_the_OpenID_Connect_sign_in_succeeds_and_gives_a_session_for_tenant_B()
    {
        var world = await NewWorldAsync();

        var token = TokenOf(await OidcSignInAsync(world.B, TestNames.Slug("osub"), world.Email));

        ShouldBeSessionOf(token, world, world.B);
    }

    [Fact]
    public async Task Tenant_B_refuses_Google_at_the_start_and_at_the_callback_even_for_an_account_tenant_A_linked()
    {
        var world = await NewWorldAsync();
        var subject = TestNames.Slug("gsub");
        TokenOf(await GoogleCallbackAsync(world.A, subject, world.Email));
        (await GoogleStartAsync(world.A)).Should().Be(HttpStatusCode.Redirect, "tenant A lists Google, so the same request starts a flow there");

        (await GoogleStartAsync(world.B)).Should().Be(HttpStatusCode.NotFound, "tenant B lists the OpenID Connect provider only");
        var callback = await GoogleCallbackAsync(world.B, subject, world.Email);

        callback.StatusCode.Should().Be(HttpStatusCode.NotFound, "the Google account tenant A linked signs nobody in to tenant B");
        callback.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task Tenant_A_refuses_the_OpenID_Connect_provider_at_the_start_and_at_the_callback_even_for_an_account_tenant_B_linked()
    {
        var world = await NewWorldAsync();
        var subject = TestNames.Slug("osub");
        TokenOf(await OidcSignInAsync(world.B, subject, world.Email));
        (await OidcStartStatusAsync(world.B)).Should().Be(HttpStatusCode.Redirect, "tenant B lists the provider, so the same request starts a flow there");

        (await OidcStartStatusAsync(world.A)).Should().Be(HttpStatusCode.NotFound, "tenant A lists Google only");
        var callback = await OidcCallbackAsync(world.A, "code-" + Guid.NewGuid().ToString("N"), "state", flowCookie: null);

        callback.StatusCode.Should().Be(HttpStatusCode.NotFound, "the provider answers 404 before it reads any flow, whatever the account");
        callback.Headers.Location.Should().BeNull();
    }

    [Fact]
    public async Task Tenant_B_refuses_a_passkey_tenant_A_registered_and_the_same_assertion_signs_in_to_A()
    {
        var world = await NewWorldAsync();
        using var key = await RegisterPasskeyAsync(world);
        var options = await PasskeyOptionsAsync(world.A);
        var assertion = key.Get(options, BaseUrl, RpId, 1);

        using (var client = Client(world.B))
        {
            var start = await client.PostAsync(StartPasskey, null, Ct);
            start.StatusCode.Should().Be(HttpStatusCode.Forbidden, "tenant B does not name passkey");
            (await start.Content.ReadAsStringAsync(Ct)).Should().Contain(PasskeyRefused);
        }

        var elsewhere = await PasskeyFinishAsync(world.B, assertion);
        var home = await PasskeyFinishAsync(world.A, assertion);

        elsewhere.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the passkey belongs to tenant A");
        (await elsewhere.Content.ReadAsStringAsync(Ct)).Should().Contain(PasskeyRefused);
        home.StatusCode.Should().Be(HttpStatusCode.OK, "the same assertion is good in tenant A, so the refusal in B was about the tenant");
    }

    [Fact]
    public async Task Each_tenants_sign_in_page_offers_only_its_own_methods()
    {
        var world = await NewWorldAsync();

        var listedA = await ProvidersAsync(world.A);
        var listedB = await ProvidersAsync(world.B);

        listedA.GetProperty("google").GetBoolean().Should().BeTrue();
        listedA.GetProperty("oidc").GetArrayLength().Should().Be(0, "tenant A lists no OpenID Connect provider");
        listedB.GetProperty("google").GetBoolean().Should().BeFalse("tenant B does not list Google");
        listedB.GetProperty("oidc").EnumerateArray().Select(p => p.GetProperty("name").GetString()).Should().Equal(OidcName);
        (await MethodsAsync(world.A)).Should().Contain("passkey");
        (await MethodsAsync(world.B)).Should().NotContain("passkey", "tenant B does not name passkey");
    }

    private async Task<JsonElement> ProvidersAsync(string club)
    {
        using var client = Client();
        var response = await client.GetAsync($"/api/auth/providers?club={club}", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await BodyAsync(response);
    }

    private async Task<List<string?>> MethodsAsync(string tenant)
    {
        using var client = Client(tenant);
        var response = await client.GetAsync("/api/auth/methods", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await BodyAsync(response)).GetProperty("methods").EnumerateArray().Select(e => e.GetString()).ToList();
    }

    [Fact]
    public async Task A_session_of_one_tenant_is_refused_by_the_other_and_accepted_by_its_own()
    {
        var world = await NewWorldAsync();
        using var key = await RegisterPasskeyAsync(world);
        var tokenA = await PasskeySessionAsync(world.A, key);
        var tokenB = TokenOf(await OidcSignInAsync(world.B, TestNames.Slug("osub"), world.Email));

        var ownA = await PasskeyListAsync(world.A, tokenA);
        var ownB = await PasskeyListAsync(world.B, tokenB);
        var aOnB = await PasskeyListAsync(world.B, tokenA);
        var bOnA = await PasskeyListAsync(world.A, tokenB);

        ownA.StatusCode.Should().Be(HttpStatusCode.OK, "tenant A's token is good in tenant A");
        (await BodyAsync(ownA)).GetProperty("items").GetArrayLength().Should().Be(1, "tenant A holds the one passkey");
        ownB.StatusCode.Should().Be(HttpStatusCode.OK, "tenant B's token is good in tenant B");
        (await BodyAsync(ownB)).GetProperty("items").GetArrayLength().Should().Be(0, "the passkey was registered in tenant A, so tenant B lists none");
        aOnB.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await aOnB.Content.ReadAsStringAsync(Ct)).Should().Contain(SessionRefused);
        bOnA.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await bOnA.Content.ReadAsStringAsync(Ct)).Should().Contain(SessionRefused);
    }

    [Fact]
    public async Task The_person_stays_one_user_with_a_membership_a_role_and_a_sign_in_of_their_own_in_each_tenant()
    {
        var world = await NewWorldAsync();
        var googleSubject = TestNames.Slug("gsub");
        var oidcSubject = TestNames.Slug("osub");
        using var key = await RegisterPasskeyAsync(world);
        await PasskeySessionAsync(world.A, key);
        TokenOf(await GoogleCallbackAsync(world.A, googleSubject, world.Email));
        TokenOf(await OidcSignInAsync(world.B, oidcSubject, world.Email));

        using var scope = _host!.Services.CreateScope();
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        var users = await query.Query<User>().Where(u => u.Email == world.Email).ToListAsync(Ct);
        var memberships = await query.Query<Membership>().Where(m => m.UserId == world.UserId).ToListAsync(Ct);
        var passkeys = await query.Query<PasskeyCredential>().Where(c => c.UserId == world.UserId).ToListAsync(Ct);
        var google = await query.LoadAsync<ExternalIdentity>(ExternalIdentity.KeyOf(ExternalProviders.Google, googleSubject), Ct);
        var oidc = await query.LoadAsync<ExternalIdentity>(ExternalIdentity.KeyOf(OidcStubProvider.Authority, oidcSubject), Ct);

        users.Should().HaveCount(1, "the email is unique, so no sign-in made a second user");
        users[0].Id.Should().Be(world.UserId);
        memberships.Should().HaveCount(2, "no sign-in made a membership the person did not have");
        memberships.Single(m => m.TenantSlug == world.A).RoleIds.Should().Equal(world.RoleA);
        memberships.Single(m => m.TenantSlug == world.B).RoleIds.Should().Equal(world.RoleB);
        passkeys.Should().HaveCount(1);
        passkeys[0].TenantSlug.Should().Be(world.A, "the passkey signs in to the tenant it was registered in and no other");
        google.Should().NotBeNull("tenant A's Google sign-in linked the account");
        google!.UserId.Should().Be(world.UserId);
        google.Provider.Should().Be(ExternalProviders.Google);
        oidc.Should().NotBeNull("tenant B's OpenID Connect sign-in linked the account");
        oidc!.UserId.Should().Be(world.UserId);
        oidc.Provider.Should().Be(OidcName);
    }
}
