using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Auth;

/// <summary>
/// Passkey sign-in (#854): a signed-in user registers a passkey, then signs in with it. The
/// authenticator is a software one (<see cref="SoftwareAuthenticator"/>), so the server verifies real
/// attestation and assertion bytes. The "auth" limit is 5 requests per 15 minutes per client address,
/// so each group of calls takes an address of its own through <see cref="TestRemoteIpFilter"/>.
/// </summary>
[Collection("Integration2")]
public class PasskeyTests
{
    private const string Origin = "https://passkeys.example.com";
    private const string RpId = "passkeys.example.com";
    private const string StartSignIn = "/api/auth/passkeys/sign-in/start";
    private const string FinishSignIn = "/api/auth/passkeys/sign-in/finish";
    private const string StartRegister = "/api/auth/passkeys/register/start";
    private const string FinishRegister = "/api/auth/passkeys/register/finish";

    private static readonly object HostGate = new();
    private static WebApplicationFactory<Program>? _host;
    private static int _ip;

    private readonly IntegrationTestFixture _fixture;

    public PasskeyTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Host()
    {
        lock (HostGate)
        {
            return _host ??= _fixture.WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, TestRemoteIpFilter>());
                builder.ConfigureAppConfiguration((_, config) =>
                    config.AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = Origin }));
            });
        }
    }

    private HttpClient Client(string? tenant = null, string? bearer = null, string? ip = null)
    {
        var client = Host().CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ip ?? $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1");
        if (tenant is not null && tenant != Tenant.DefaultSlug)
        {
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        }

        if (bearer is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return client;
    }

    private sealed record Person(Guid UserId, string Slug);

    /// <summary>A user who is an active member of a tenant whose sign-in policy names <paramref name="methods"/>. No methods means the default tenant.</summary>
    private async Task<Person> PersonAsync(string[]? methods = null, string? slug = null, Guid? existingUser = null)
    {
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var userId = existingUser ?? Guid.NewGuid();
        if (existingUser is null)
        {
            session.Store(new User
            {
                Id = userId,
                Username = $"pk-{userId:N}",
                Email = $"pk-{userId:N}@example.com",
                PasswordHash = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString()),
            });
        }

        if (methods is null && slug is null)
        {
            await session.SaveChangesAsync(Ct);
            return new Person(userId, Tenant.DefaultSlug);
        }

        slug ??= $"pk-{Guid.NewGuid():N}"[..16];
        var role = new Role { Id = Guid.NewGuid(), Name = $"member-{Guid.NewGuid():N}"[..16], TenantSlug = slug };
        session.Store(role);
        if (await session.Query<Tenant>().AnyAsync(t => t.Slug == slug, Ct) is false)
        {
            session.Store(new Tenant
            {
                Id = Guid.NewGuid(), Slug = slug, Name = slug,
                SignIn = new TenantSignInPolicy { Methods = (methods ?? []).ToList() },
            });
        }

        session.Store(new Membership
        {
            Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug, Status = MembershipStatus.Active, RoleIds = [role.Id],
        });
        await session.SaveChangesAsync(Ct);
        return new Person(userId, slug);
    }

    private async Task<string> TokenAsync(Person person)
    {
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var user = await session.LoadAsync<User>(person.UserId, Ct);
        var issued = await scope.ServiceProvider.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(user!, person.Slug, ct: Ct);
        issued.Allowed.Should().BeTrue("the seeded member may hold a token");
        return issued.Token;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private async Task<JsonElement> OptionsOfAsync(HttpResponseMessage start)
    {
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync(Ct));
        return (await BodyAsync(start)).GetProperty("options");
    }

    private async Task<SoftwareAuthenticator> RegisterAsync(Person person, string name = "laptop", uint signCount = 0)
    {
        var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, await TokenAsync(person));
        var options = await OptionsOfAsync(await client.PostAsync(StartRegister, null, Ct));

        var finish = await client.PostAsJsonAsync(FinishRegister, new { name, credential = key.Create(options, Origin, RpId, signCount) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.Created, await finish.Content.ReadAsStringAsync(Ct));
        return key;
    }

    private async Task<JsonElement> StartSignInAsync(string slug)
    {
        using var client = Client(slug);
        return await OptionsOfAsync(await client.PostAsync(StartSignIn, null, Ct));
    }

    private async Task<HttpResponseMessage> FinishSignInAsync(string slug, JsonElement credential)
    {
        using var client = Client(slug);
        return await client.PostAsJsonAsync(FinishSignIn, new { credential }, Ct);
    }

    private async Task<HttpResponseMessage> SignInAsync(
        string slug, SoftwareAuthenticator key, uint signCount = 1, string origin = Origin, bool userVerified = true, bool withUserHandle = true)
    {
        var options = await StartSignInAsync(slug);
        return await FinishSignInAsync(slug, key.Get(options, origin, RpId, signCount, withUserHandle, userVerified));
    }

    private async Task<T> InSessionAsync<T>(Func<IDocumentSession, Task<T>> work)
    {
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var result = await work(session);
        await session.SaveChangesAsync(Ct);
        return result;
    }

    private static string ChallengeId(JsonElement options) =>
        Convert.ToHexStringLower(SHA256.HashData(SoftwareAuthenticator.Decode(options.GetProperty("challenge").GetString()!)));

    private async Task ShouldBeRefusedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("\"token\"").And.NotContain("refreshToken");
    }

    [Fact]
    public async Task A_registered_passkey_signs_in_and_returns_tokens()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        var response = await SignInAsync(person.Slug, key);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await BodyAsync(response);
        body.GetProperty("token").GetString().Should().NotBeNullOrEmpty();
        body.GetProperty("refreshToken").GetString().Should().NotBeNullOrEmpty();

        using var signedIn = Client(person.Slug, body.GetProperty("token").GetString());
        var list = await signedIn.GetAsync("/api/auth/passkeys", Ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK, "the token it returned is a working one");

        var rows = await InSessionAsync(async s => (await s.Query<RefreshToken>().Where(r => r.UserId == person.UserId).ToListAsync(Ct)).ToList());
        rows.Should().ContainSingle().Which.SignInMethod.Should().Be("passkey");
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct));
        audit.Select(a => a.Action).Should().Contain(["auth.passkey.registered", "auth.login.succeeded"]);
    }

    [Fact]
    public async Task Registering_lists_the_passkey_under_its_name_and_never_shows_the_key()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person, "work laptop");

        using var client = Client(person.Slug, await TokenAsync(person));
        var response = await client.GetAsync("/api/auth/passkeys", Ct);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var items = JsonDocument.Parse(raw).RootElement.GetProperty("items").EnumerateArray().ToList();
        items.Should().ContainSingle();
        items[0].GetProperty("name").GetString().Should().Be("work laptop");
        raw.Should().NotContain(SoftwareAuthenticator.Encode(key.CredentialId));
    }

    [Fact]
    public async Task A_replayed_challenge_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);
        var credential = key.Get(options, Origin, RpId, signCount: 1);

        var first = await FinishSignInAsync(person.Slug, credential);
        var second = await FinishSignInAsync(person.Slug, credential);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldBeRefusedAsync(second);
    }

    [Fact]
    public async Task A_finish_that_fails_still_spends_the_challenge()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);

        var wrong = await FinishSignInAsync(person.Slug, key.Get(options, "https://evil.example.com", RpId, signCount: 1));
        var right = await FinishSignInAsync(person.Slug, key.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(wrong);
        await ShouldBeRefusedAsync(right);
    }

    [Fact]
    public async Task A_wrong_origin_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        var response = await SignInAsync(person.Slug, key, origin: "https://evil.example.com");

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_wrong_relying_party_id_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);

        var response = await FinishSignInAsync(person.Slug, key.Get(options, Origin, "other.example.com", signCount: 1));

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_registration_from_a_wrong_origin_is_refused_and_stores_nothing()
    {
        var person = await PersonAsync();
        using var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, await TokenAsync(person));
        var options = await OptionsOfAsync(await client.PostAsync(StartRegister, null, Ct));

        var finish = await client.PostAsJsonAsync(
            FinishRegister, new { name = "x", credential = key.Create(options, "https://evil.example.com", RpId) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_sign_count_going_backwards_is_refused_and_audited()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        (await SignInAsync(person.Slug, key, signCount: 10)).StatusCode.Should().Be(HttpStatusCode.OK);
        var behind = await SignInAsync(person.Slug, key, signCount: 3);
        var same = await SignInAsync(person.Slug, key, signCount: 10);
        var ahead = await SignInAsync(person.Slug, key, signCount: 11);

        await ShouldBeRefusedAsync(behind);
        await ShouldBeRefusedAsync(same);
        ahead.StatusCode.Should().Be(HttpStatusCode.OK, "a counter that moves forward again is a genuine authenticator");
        var failures = await InSessionAsync(async s => await s.Query<AuditEvent>()
            .Where(a => a.ActorUserId == person.UserId && a.Action == "auth.login.failed").ToListAsync(Ct));
        failures.Should().HaveCount(2);
        failures.Should().OnlyContain(f => f.Metadata!["reason"].ToString() == "sign_count_regressed");
    }

    [Fact]
    public async Task An_authenticator_that_never_counts_signs_in_every_time()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        (await SignInAsync(person.Slug, key, signCount: 0)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SignInAsync(person.Slug, key, signCount: 0)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_expired_challenge_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);
        await InSessionAsync(async s =>
        {
            var row = await s.LoadAsync<PasskeyChallenge>(ChallengeId(options), Ct);
            row.Should().NotBeNull();
            row!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            s.Store(row);
            return true;
        });

        var response = await FinishSignInAsync(person.Slug, key.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_challenge_nobody_issued_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var invented = JsonSerializer.SerializeToElement(new { challenge = SoftwareAuthenticator.Encode(RandomNumberGenerator.GetBytes(32)) });

        var response = await FinishSignInAsync(person.Slug, key.Get(invented, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_passkey_that_is_not_user_verified_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        var response = await SignInAsync(person.Slug, key, userVerified: false);

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task An_assertion_with_no_user_handle_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);

        var response = await SignInAsync(person.Slug, key, withUserHandle: false);

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_passkey_of_a_blocked_user_is_refused_and_audited()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        await InSessionAsync(async s =>
        {
            var user = await s.LoadAsync<User>(person.UserId, Ct);
            user!.BlockedAt = DateTime.UtcNow;
            s.Store(user);
            return true;
        });

        var response = await SignInAsync(person.Slug, key);

        await ShouldBeRefusedAsync(response);
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct));
        audit.Select(a => a.Action).Should().Contain(AccountBlock.LoginAuditAction);
        (await InSessionAsync(s => s.Query<RefreshToken>().CountAsync(r => r.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_user_who_left_the_tenant_is_refused_even_with_a_good_passkey()
    {
        var person = await PersonAsync(["passkey"]);
        using var key = await RegisterAsync(person);
        await InSessionAsync(async s =>
        {
            var membership = await s.Query<Membership>().FirstAsync(m => m.UserId == person.UserId && m.TenantSlug == person.Slug, Ct);
            membership.Status = MembershipStatus.Removed;
            s.Store(membership);
            return true;
        });

        var response = await SignInAsync(person.Slug, key);

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_user_with_MFA_enrolled_gets_a_challenge_and_no_tokens()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        await InSessionAsync(s =>
        {
            s.Store(new MfaSecret { Id = person.UserId, Enabled = true, EncryptedSecret = "not-read" });
            return Task.FromResult(true);
        });

        var response = await SignInAsync(person.Slug, key);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await BodyAsync(response);
        body.GetProperty("requiresMfa").GetBoolean().Should().BeTrue();
        body.GetProperty("mfaChallengeToken").GetString().Should().NotBeNullOrEmpty();
        body.GetProperty("token").GetString().Should().BeEmpty();
        (await InSessionAsync(s => s.Query<RefreshToken>().CountAsync(r => r.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_passkey_registered_in_one_tenant_does_not_sign_in_to_another()
    {
        var first = await PersonAsync(["passkey"]);
        var second = await PersonAsync(["passkey"], existingUser: first.UserId);
        using var key = await RegisterAsync(first);

        var elsewhere = await SignInAsync(second.Slug, key);
        var home = await SignInAsync(first.Slug, key);

        await ShouldBeRefusedAsync(elsewhere);
        home.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_challenge_started_for_one_user_cannot_register_a_passkey_for_another()
    {
        var owner = await PersonAsync();
        var other = await PersonAsync();
        using var key = new SoftwareAuthenticator();
        using var ownerClient = Client(owner.Slug, await TokenAsync(owner));
        using var otherClient = Client(other.Slug, await TokenAsync(other));
        var options = await OptionsOfAsync(await ownerClient.PostAsync(StartRegister, null, Ct));
        var credential = key.Create(options, Origin, RpId);

        var stolen = await otherClient.PostAsJsonAsync(FinishRegister, new { name = "x", credential }, Ct);
        var own = await ownerClient.PostAsJsonAsync(FinishRegister, new { name = "x", credential }, Ct);

        stolen.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        own.StatusCode.Should().Be(HttpStatusCode.Created, "the other user's attempt did not spend the owner's challenge");
    }

    [Fact]
    public async Task Tenant_A_allows_social_and_passkey_and_tenant_B_allows_social_only_and_each_is_refused_the_others_methods()
    {
        var a = await PersonAsync([TenantSignInPolicy.Social, TenantSignInPolicy.Passkey]);
        var b = await PersonAsync([TenantSignInPolicy.Social]);
        using var key = await RegisterAsync(a);
        string[] refusedPasskey = [StartSignIn, FinishSignIn];

        // A signs in with its passkey, and is refused what it does not name.
        (await SignInAsync(a.Slug, key)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldRefuseTenantAsync(a.Slug, "/api/auth/login", new { username = "nobody", password = "wrong" }, "password");
        await ShouldRefuseTenantAsync(a.Slug, "/api/auth/otp/request", new { email = "nobody@example.com" }, "otp");
        await ShouldRefuseTenantAsync(a.Slug, "/api/auth/magic-link/request", new { email = "nobody@example.com" }, "magic-link");

        // B names social alone: every passkey route is refused, registration included.
        foreach (var path in refusedPasskey)
        {
            await ShouldRefuseTenantAsync(b.Slug, path, path == FinishSignIn ? new { credential = new { } } : null, "passkey");
        }

        using var bClient = Client(b.Slug, await TokenAsync(b));
        foreach (var path in new[] { StartRegister, FinishRegister })
        {
            var refused = await bClient.PostAsJsonAsync(path, new { name = "x", credential = new { } }, Ct);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
            (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("This tenant does not allow passkey sign-in.");
        }

        // Both name social, which is the gate every provider sign-in asks.
        using var scope = Host().Services.CreateScope();
        var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        (await TenantSignIn.AllowsAsync(query, a.Slug, TenantSignInPolicy.Social, Ct)).Should().BeTrue();
        (await TenantSignIn.AllowsAsync(query, b.Slug, TenantSignInPolicy.Social, Ct)).Should().BeTrue();
        (await TenantSignIn.AllowsAsync(query, b.Slug, TenantSignInPolicy.Passkey, Ct)).Should().BeFalse();
    }

    private async Task ShouldRefuseTenantAsync(string slug, string path, object? body, string method)
    {
        using var client = Client(slug);
        var response = body is null ? await client.PostAsync(path, null, Ct) : await client.PostAsJsonAsync(path, body, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain($"This tenant does not allow {method} sign-in.");
    }

    [Fact]
    public async Task The_methods_list_names_passkey_only_for_a_tenant_that_allows_it()
    {
        var a = await PersonAsync([TenantSignInPolicy.Social, TenantSignInPolicy.Passkey]);
        var b = await PersonAsync([TenantSignInPolicy.Social]);
        var passwordOnly = await PersonAsync([TenantSignInPolicy.Password]);

        (await MethodsAsync(a.Slug)).Should().Equal("passkey");
        (await MethodsAsync(b.Slug)).Should().BeEmpty();
        (await MethodsAsync(passwordOnly.Slug)).Should().Equal("password");
        (await MethodsAsync(Tenant.DefaultSlug)).Should().Contain("passkey", "an empty list allows every built-in method");
    }

    [Fact]
    public async Task The_methods_list_leaves_passkey_out_when_the_deployment_has_no_public_url()
    {
        using var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1");

        var response = await client.GetFromJsonAsync<JsonElement>("/api/auth/methods", Ct);

        response.GetProperty("methods").EnumerateArray().Select(e => e.GetString()).Should().NotContain("passkey");
    }

    private async Task<string[]> MethodsAsync(string slug)
    {
        using var client = Client(slug);
        var response = await client.GetAsync("/api/auth/methods", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await BodyAsync(response);
        return body.GetProperty("methods").EnumerateArray().Select(e => e.GetString()!).ToArray();
    }

    [Fact]
    public async Task A_user_cannot_list_or_delete_another_users_passkey()
    {
        var owner = await PersonAsync();
        var other = await PersonAsync();
        using var key = await RegisterAsync(owner);
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == owner.UserId, Ct))).Id;

        using var otherClient = Client(other.Slug, await TokenAsync(other));
        var theirList = await BodyAsync(await otherClient.GetAsync("/api/auth/passkeys", Ct));
        var theirDelete = await otherClient.DeleteAsync($"/api/auth/passkeys/{id}", Ct);

        theirList.GetProperty("items").GetArrayLength().Should().Be(0);
        theirList.GetProperty("totalItems").GetInt32().Should().Be(0);
        theirDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SignInAsync(owner.Slug, key)).StatusCode.Should().Be(HttpStatusCode.OK, "the passkey is still there");

        using var ownerClient = Client(owner.Slug, await TokenAsync(owner));
        (await BodyAsync(await ownerClient.GetAsync("/api/auth/passkeys", Ct))).GetProperty("items").GetArrayLength().Should().Be(1);
        (await ownerClient.DeleteAsync($"/api/auth/passkeys/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await BodyAsync(await ownerClient.GetAsync("/api/auth/passkeys", Ct))).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_deleted_passkey_no_longer_signs_in()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == person.UserId, Ct))).Id;
        using var client = Client(person.Slug, await TokenAsync(person));
        (await client.DeleteAsync($"/api/auth/passkeys/{id}", Ct)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await SignInAsync(person.Slug, key);

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task Registering_needs_a_signed_in_user()
    {
        using var client = Client();

        (await client.PostAsync(StartRegister, null, Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.DeleteAsync($"/api/auth/passkeys/{Guid.NewGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_token_for_another_tenant_cannot_register_here()
    {
        var home = await PersonAsync(["passkey"]);
        var elsewhere = await PersonAsync(["passkey"]);
        using var client = Client(elsewhere.Slug, await TokenAsync(home));

        var response = await client.PostAsync(StartRegister, null, Ct);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_sign_in_routes_are_limited_by_the_auth_policy()
    {
        var ip = $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1";
        using var client = Client(ip: ip);

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            codes.Add((await client.PostAsync(StartSignIn, null, Ct)).StatusCode);
        }

        codes.Take(5).Should().OnlyContain(c => c == HttpStatusCode.OK);
        codes[5].Should().Be(HttpStatusCode.TooManyRequests);
    }
}
