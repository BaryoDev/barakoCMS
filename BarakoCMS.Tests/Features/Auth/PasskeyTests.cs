using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Infrastructure.Auth.Passkeys;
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
    private const string Password = "Passkey-Test-Pw-1!";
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
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["App:BaseUrl"] = Origin,
                        // The default tenant has no policy to name passkey in, so the deployment turns them on for it.
                        ["Passkeys:Enabled"] = "true",
                    }));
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
                PasswordHash = PasswordHashing.Hash(Password),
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

    /// <summary>Starts a registration with the proof an account with a password gives: the current password.</summary>
    private static async Task<HttpResponseMessage> StartRegistrationAsync(HttpClient client, string? password = Password, string? stepUp = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, StartRegister) { Content = JsonContent.Create(new { currentPassword = password }) };
        if (stepUp is not null)
        {
            request.Headers.Add("X-Step-Up", stepUp);
        }

        return await client.SendAsync(request, Ct);
    }

    /// <summary>Removes a passkey with the proof an account with a password gives: the current password in the body.</summary>
    private static async Task<HttpResponseMessage> DeletePasskeyAsync(HttpClient client, Guid id, string? password = Password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/auth/passkeys/{id}");
        if (password is not null)
        {
            request.Content = JsonContent.Create(new { currentPassword = password });
        }

        return await client.SendAsync(request, Ct);
    }

    private async Task<SoftwareAuthenticator> RegisterAsync(Person person, string name = "laptop", uint signCount = 0, string? token = null)
    {
        var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, token ?? await TokenAsync(person));
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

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
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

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
        var options = await OptionsOfAsync(await StartRegistrationAsync(ownerClient));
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
    public async Task The_methods_list_names_passkey_only_for_a_tenant_that_names_it()
    {
        var a = await PersonAsync([TenantSignInPolicy.Social, TenantSignInPolicy.Passkey]);
        var b = await PersonAsync([TenantSignInPolicy.Social]);
        var passwordOnly = await PersonAsync([TenantSignInPolicy.Password]);
        var empty = await PersonAsync([]);

        (await MethodsAsync(a.Slug)).Should().Equal("passkey");
        (await MethodsAsync(b.Slug)).Should().BeEmpty();
        (await MethodsAsync(passwordOnly.Slug)).Should().Equal("password");
        (await MethodsAsync(empty.Slug)).Should().Contain("password").And.NotContain("passkey", "an empty list means what it meant before passkeys existed");
        (await MethodsAsync(Tenant.DefaultSlug)).Should().Contain("passkey", "this host turns them on for the default tenant");
        (await MethodsAsync("nobody-registered-this")).Should().NotContain("passkey");
    }

    [Fact]
    public async Task An_empty_methods_list_does_not_allow_passkey_and_naming_it_does()
    {
        var empty = await PersonAsync([]);
        var named = await PersonAsync([TenantSignInPolicy.Password, TenantSignInPolicy.Passkey]);

        await ShouldRefuseTenantAsync(empty.Slug, StartSignIn, null, "passkey");
        using var client = Client(empty.Slug, await TokenAsync(empty));
        (await StartRegistrationAsync(client)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await StartSignInAsync(named.Slug)).GetProperty("challenge").GetString().Should().NotBeNullOrEmpty();
        new TenantSignInPolicy().Allows(TenantSignInPolicy.Passkey).Should().BeFalse();
        new TenantSignInPolicy().Allows(TenantSignInPolicy.Password).Should().BeTrue();
        new TenantSignInPolicy().Allows(TenantSignInPolicy.MagicLink).Should().BeTrue();
        new TenantSignInPolicy { Methods = [TenantSignInPolicy.Passkey] }.Allows(TenantSignInPolicy.Password).Should().BeFalse();
    }

    [Fact]
    public async Task The_default_tenant_has_passkeys_only_when_the_deployment_turns_them_on()
    {
        using var host = HostWith(("App:BaseUrl", Origin));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1");

        (await client.GetFromJsonAsync<JsonElement>("/api/auth/methods", Ct)).GetProperty("methods").EnumerateArray()
            .Select(e => e.GetString()).Should().NotContain("passkey");
        (await client.PostAsync(StartSignIn, null, Ct)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private WebApplicationFactory<Program> HostWith(params (string Key, string? Value)[] settings) =>
        _fixture.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(s => s.AddSingleton<IStartupFilter, TestRemoteIpFilter>());
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)).ToList()));
        });

    [Fact]
    public async Task A_request_with_a_different_host_and_no_origins_set_is_refused()
    {
        // No App:BaseUrl and no Passkeys:Origins. The Host header is the caller's, so it is no origin.
        // The tenant names passkey, so the tenant gate passes and the refusal is the relying party's. Without
        // X-Tenant the host's leading label would name a tenant nobody registered, and the gate answers 403 first.
        var person = await PersonAsync([TenantSignInPolicy.Password, TenantSignInPolicy.Passkey]);
        using var host = HostWith(("AllowedHosts", "*"));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1");
        client.DefaultRequestHeaders.Add("X-Tenant", person.Slug);
        client.DefaultRequestHeaders.Host = RpId;

        (await client.GetFromJsonAsync<JsonElement>("/api/auth/methods", Ct)).GetProperty("methods").EnumerateArray()
            .Select(e => e.GetString()).Should().NotContain("passkey");
        (await client.PostAsync(StartSignIn, null, Ct)).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Theory]
    [InlineData("Passkeys:Origins:0", "not a url")]
    [InlineData("Passkeys:Origins:0", "https://passkeys.example.com/with/a/path")]
    [InlineData("Passkeys:Origins:0", "http://passkeys.example.com")]
    [InlineData("Passkeys:Origins:0", "https://other.example.org")]
    [InlineData("Passkeys:RpId", "not a host name")]
    public async Task A_malformed_setting_makes_passkeys_unavailable_and_the_methods_list_still_answers(string key, string value)
    {
        using var host = HostWith(("App:BaseUrl", Origin), ("Passkeys:Enabled", "true"), (key, value));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:854:{Interlocked.Increment(ref _ip):x}::1");

        var methods = await client.GetAsync("/api/auth/methods", Ct);
        var start = await client.PostAsync(StartSignIn, null, Ct);

        methods.StatusCode.Should().Be(HttpStatusCode.OK, "an anonymous request must not hear about a bad setting as a 500");
        (await BodyAsync(methods)).GetProperty("methods").EnumerateArray().Select(e => e.GetString()).Should().NotContain("passkey");
        start.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task A_second_registration_excludes_every_passkey_the_user_holds_in_any_tenant()
    {
        var first = await PersonAsync([TenantSignInPolicy.Passkey]);
        var second = await PersonAsync([TenantSignInPolicy.Passkey], existingUser: first.UserId);
        using var key = await RegisterAsync(first);
        using var client = Client(second.Slug, await TokenAsync(second));

        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

        options.GetProperty("excludeCredentials").EnumerateArray().Select(e => e.GetProperty("id").GetString())
            .Should().Contain(SoftwareAuthenticator.Encode(key.CredentialId), "the same authenticator would otherwise replace it");
    }

    [Fact]
    public async Task Registration_asks_for_ES256_and_RS256_only()
    {
        var person = await PersonAsync();
        using var client = Client(person.Slug, await TokenAsync(person));

        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

        options.GetProperty("pubKeyCredParams").EnumerateArray().Select(e => e.GetProperty("alg").GetInt32()).Should().Equal(-7, -257);
    }

    [Fact]
    public async Task The_methods_list_leaves_passkey_out_when_the_deployment_has_no_public_url()
    {
        using var host = HostWith(("Passkeys:Enabled", "true"));
        using var client = host.CreateClient();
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
        var theirDelete = await DeletePasskeyAsync(otherClient, id);

        theirList.GetProperty("items").GetArrayLength().Should().Be(0);
        theirList.GetProperty("totalItems").GetInt32().Should().Be(0);
        theirDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SignInAsync(owner.Slug, key)).StatusCode.Should().Be(HttpStatusCode.OK, "the passkey is still there");

        using var ownerClient = Client(owner.Slug, await TokenAsync(owner));
        (await BodyAsync(await ownerClient.GetAsync("/api/auth/passkeys", Ct))).GetProperty("items").GetArrayLength().Should().Be(1);
        (await DeletePasskeyAsync(ownerClient, id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await BodyAsync(await ownerClient.GetAsync("/api/auth/passkeys", Ct))).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_deleted_passkey_no_longer_signs_in()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == person.UserId, Ct))).Id;
        using var client = Client(person.Slug, await TokenAsync(person));
        (await DeletePasskeyAsync(client, id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await SignInAsync(person.Slug, key);

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task Registering_needs_a_signed_in_user()
    {
        using var client = Client();

        (await StartRegistrationAsync(client)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.DeleteAsync($"/api/auth/passkeys/{Guid.NewGuid()}", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_token_for_another_tenant_cannot_register_here()
    {
        var home = await PersonAsync(["passkey"]);
        var elsewhere = await PersonAsync(["passkey"]);
        using var client = Client(elsewhere.Slug, await TokenAsync(home));

        var response = await StartRegistrationAsync(client);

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

    // Proof of ownership before a passkey is added.

    [Fact]
    public async Task Registering_without_proof_is_refused_audited_and_issues_no_challenge()
    {
        var person = await PersonAsync();
        using var client = Client(person.Slug, await TokenAsync(person));

        var none = await StartRegistrationAsync(client, password: null);
        var wrong = await StartRegistrationAsync(client, password: "not the password");

        none.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrong.Content.ReadAsStringAsync(Ct)).Should().Contain("Current password is incorrect.");
        (await InSessionAsync(s => s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct));
        audit.Select(a => a.Action).Should().Contain("auth.passkey.registration_refused");
    }

    [Fact]
    public async Task An_account_with_MFA_needs_a_step_up_token_and_the_password_is_not_enough()
    {
        var person = await PersonAsync();
        await InSessionAsync(s =>
        {
            s.Store(new MfaSecret { Id = person.UserId, Enabled = true, EncryptedSecret = "not-read" });
            return Task.FromResult(true);
        });
        using var client = Client(person.Slug, await TokenAsync(person));
        var passwordOnly = await StartRegistrationAsync(client);
        var other = await StartRegistrationAsync(client, stepUp: StepUpFor(Guid.NewGuid()));
        var proven = await StartRegistrationAsync(client, password: null, stepUp: StepUpFor(person.UserId));

        passwordOnly.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        passwordOnly.Headers.GetValues("X-Step-Up-Required").Should().Contain("true");
        other.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a step-up token is for one user");
        proven.StatusCode.Should().Be(HttpStatusCode.OK, await proven.Content.ReadAsStringAsync(Ct));
    }

    private async Task<Person> PersonWithNoPasswordAsync()
    {
        var person = await PersonAsync();
        await InSessionAsync(async s =>
        {
            var user = await s.LoadAsync<User>(person.UserId, Ct);
            user!.PasswordHash = string.Empty;
            s.Store(user);
            return true;
        });
        return person;
    }

    /// <summary>Stores a refresh row for <paramref name="rawToken"/>. A null session id is a row from before sessions.</summary>
    private Task SessionRowAsync(Person person, string rawToken, Guid? sessionId, DateTime? startedAt, string? method) =>
        InSessionAsync(s =>
        {
            s.Store(new RefreshToken
            {
                Id = Guid.NewGuid(), TokenHash = RefreshToken.HashOf(rawToken), UserId = person.UserId,
                ExpiresAt = DateTime.UtcNow.AddDays(1), SessionId = sessionId, SessionStartedAt = startedAt, SignInMethod = method,
            });
            return Task.FromResult(true);
        });

    /// <summary>The access token a refresh of a stored row hands out.</summary>
    private async Task<string> RefreshedTokenAsync(Person person, Guid? sessionId, DateTime? startedAt, string? method)
    {
        var raw = Guid.NewGuid().ToString("N");
        await SessionRowAsync(person, raw, sessionId, startedAt, method);
        using var client = Client(person.Slug);
        var refreshed = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = raw }, Ct);
        refreshed.StatusCode.Should().Be(HttpStatusCode.OK, await refreshed.Content.ReadAsStringAsync(Ct));
        return (await BodyAsync(refreshed)).GetProperty("token").GetString()!;
    }

    [Fact]
    public async Task An_account_with_no_password_needs_a_sign_in_from_the_last_few_minutes()
    {
        var person = await PersonWithNoPasswordAsync();
        using var recent = Client(person.Slug, await TokenForSessionAsync(person, DateTime.UtcNow.AddMinutes(-1)));
        using var old = Client(person.Slug, await TokenForSessionAsync(person, DateTime.UtcNow.AddMinutes(-30)));
        using var noSession = Client(person.Slug, await TokenAsync(person));

        (await StartRegistrationAsync(recent, password: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var stale = await StartRegistrationAsync(old, password: null);
        stale.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await stale.Content.ReadAsStringAsync(Ct)).Should().Contain("Sign in again");
        (await StartRegistrationAsync(noSession, password: null)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "no session says nothing about when the person signed in");
    }

    private string StepUpFor(Guid userId)
    {
        using var scope = Host().Services.CreateScope();
        return StepUpToken.Create(
            scope.ServiceProvider.GetRequiredService<IJwtMinter>(), scope.ServiceProvider.GetRequiredService<IConfiguration>(), userId).Token;
    }

    private Task<string> TokenForSessionAsync(Person person, DateTime? startedAt, string? method = "code") =>
        TokenForSessionAsync(person, Guid.NewGuid(), startedAt, method);

    /// <summary>An access token for a session whose row records <paramref name="startedAt"/> and <paramref name="method"/>, either of which may be missing.</summary>
    private async Task<string> TokenForSessionAsync(Person person, Guid sessionId, DateTime? startedAt, string? method = "code")
    {
        await SessionRowAsync(person, Guid.NewGuid().ToString(), sessionId, startedAt, method);
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var user = await session.LoadAsync<User>(person.UserId, Ct);
        var issued = await scope.ServiceProvider.GetRequiredService<ITokenIssuer>()
            .IssueAccessTokenAsync(user!, person.Slug, SessionRevocation.With(null, sessionId), ct: Ct);
        issued.Allowed.Should().BeTrue();
        return issued.Token;
    }

    [Theory]
    [InlineData("apikey", "API keys are limited to the content API.")]
    [InlineData("station", "Station keys cannot use this endpoint.")]
    public async Task An_API_key_or_station_token_cannot_manage_passkeys(string authMethod, string refusal)
    {
        var person = await PersonAsync();
        string token;
        using (var scope = Host().Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<User>(person.UserId, Ct);
            token = (await scope.ServiceProvider.GetRequiredService<ITokenIssuer>()
                .IssueAccessTokenAsync(user!, person.Slug, [new System.Security.Claims.Claim("auth_method", authMethod)], ct: Ct)).Token;
        }

        using var client = Client(person.Slug, token);

        // ApiKeyScopeProcessor (API keys outside the content API) and StationScopeProcessor (stations on a
        // route that did not opt in) answer 403 before the endpoint runs. PasskeyCaller refuses both again
        // as a second line, which no request reaches while those processors stand.
        var start = await StartRegistrationAsync(client);
        var list = await client.GetAsync("/api/auth/passkeys", Ct);
        var delete = await DeletePasskeyAsync(client, Guid.NewGuid());

        foreach (var response in new[] { start, list, delete })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(refusal);
        }

        (await InSessionAsync(s => s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task Adding_and_removing_a_passkey_mails_the_owner_and_is_audited()
    {
        var person = await PersonAsync();
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();
        var to = $"pk-{person.UserId:N}@example.com";
        using var key = await RegisterAsync(person, "work <laptop>");
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == person.UserId, Ct))).Id;

        mail.Messages.Should().ContainSingle(m => m.To == to && m.Subject.Contains("added"))
            .Which.Body.Should().Contain("work &lt;laptop&gt;", "the name is HTML encoded");
        using var client = Client(person.Slug, await TokenAsync(person));
        (await DeletePasskeyAsync(client, id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        mail.Messages.Should().ContainSingle(m => m.To == to && m.Subject.Contains("removed"));
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct));
        audit.Select(a => a.Action).Should().Contain(["auth.passkey.registered", "auth.passkey.deleted"]);
    }

    // Finish: the ways it can still go wrong.

    [Fact]
    public async Task Two_finishes_with_one_challenge_sign_in_once()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);
        var credential = key.Get(options, Origin, RpId, signCount: 1);

        var both = await Task.WhenAll(
            Enumerable.Range(0, 2).Select(_ => FinishSignInAsync(person.Slug, credential)));

        both.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        both.Count(r => r.StatusCode == HttpStatusCode.BadRequest).Should().Be(1);
        (await InSessionAsync(s => s.Query<RefreshToken>().CountAsync(r => r.UserId == person.UserId, Ct))).Should().Be(1);
    }

    [Fact]
    public async Task A_second_user_registering_a_credential_id_that_exists_is_refused_cleanly()
    {
        var owner = await PersonAsync();
        var other = await PersonAsync();
        using var key = await RegisterAsync(owner);
        using var claimant = new SoftwareAuthenticator(key.CredentialId);
        using var client = Client(other.Slug, await TokenAsync(other));
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

        var finish = await client.PostAsJsonAsync(FinishRegister, new { name = "copy", credential = claimant.Create(options, Origin, RpId) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await finish.Content.ReadAsStringAsync(Ct)).Should().Contain("The passkey could not be verified.");
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == other.UserId, Ct))).Should().Be(0);
        (await SignInAsync(owner.Slug, key)).StatusCode.Should().Be(HttpStatusCode.OK, "the first owner is untouched");
    }

    [Fact]
    public async Task A_registration_without_user_verification_is_refused()
    {
        var person = await PersonAsync();
        using var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, await TokenAsync(person));
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));

        var finish = await client.PostAsJsonAsync(
            FinishRegister, new { name = "x", credential = key.Create(options, Origin, RpId, userVerified: false) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task The_cap_of_twenty_passkeys_is_checked_again_at_finish()
    {
        var person = await PersonAsync();
        using var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, await TokenAsync(person));
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));
        await InSessionAsync(s =>
        {
            for (var i = 0; i < 20; i++)
            {
                s.Store(new PasskeyCredential
                {
                    CredentialId = $"cap-{Guid.NewGuid():N}", PublicKey = "k", UserId = person.UserId, TenantSlug = person.Slug, Name = $"held {i}",
                });
            }

            return Task.FromResult(true);
        });

        var finish = await client.PostAsJsonAsync(FinishRegister, new { name = "one too many", credential = key.Create(options, Origin, RpId) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(20);
    }

    [Fact]
    public async Task A_null_or_missing_name_is_a_400_and_not_a_500()
    {
        var person = await PersonAsync();
        using var key = new SoftwareAuthenticator();
        using var client = Client(person.Slug, await TokenAsync(person));
        var options = await OptionsOfAsync(await StartRegistrationAsync(client));
        var credential = key.Create(options, Origin, RpId);

        var nullName = await client.PostAsJsonAsync(FinishRegister, new { name = (string?)null, credential }, Ct);
        var missing = await client.PostAsJsonAsync(FinishRegister, new { credential }, Ct);
        var blank = await client.PostAsJsonAsync(FinishRegister, new { name = "  ", credential }, Ct);

        nullName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(FinishRegister, new { name = "fine", credential }, Ct)).StatusCode
            .Should().Be(HttpStatusCode.Created, "a validation failure does not spend the challenge");
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Archived)]
    [InlineData(TenantStatus.Erased)]
    public async Task A_tenant_that_is_switched_off_or_erased_refuses_passkey_sign_in(TenantStatus status)
    {
        var person = await PersonAsync([TenantSignInPolicy.Passkey]);
        using var key = await RegisterAsync(person);
        var options = await StartSignInAsync(person.Slug);
        await InSessionAsync(async s =>
        {
            var tenant = await s.Query<Tenant>().FirstAsync(t => t.Slug == person.Slug, Ct);
            tenant.Status = status;
            if (status == TenantStatus.Erased)
            {
                tenant.Erasure = new TenantErasure { StartedBy = Guid.NewGuid(), CompletedAt = DateTime.UtcNow };
            }

            s.Store(tenant);
            return true;
        });

        var finish = await FinishSignInAsync(person.Slug, key.Get(options, Origin, RpId, signCount: 1));
        using var anonymous = Client(person.Slug);
        var start = await anonymous.PostAsync(StartSignIn, null, Ct);

        finish.IsSuccessStatusCode.Should().BeFalse(await finish.Content.ReadAsStringAsync(Ct));
        (await finish.Content.ReadAsStringAsync(Ct)).Should().NotContain("refreshToken");
        start.IsSuccessStatusCode.Should().BeFalse();
        (await InSessionAsync(s => s.Query<RefreshToken>().CountAsync(r => r.UserId == person.UserId, Ct))).Should().Be(0);
    }

    [Fact]
    public async Task A_signature_from_a_different_key_is_refused()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        using var impostor = new SoftwareAuthenticator(key.CredentialId) { UserHandle = key.UserHandle };

        var response = await SignInAsync(person.Slug, impostor);

        await ShouldBeRefusedAsync(response);
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>()
            .Where(a => a.ActorUserId == person.UserId && a.Action == "auth.login.failed").ToListAsync(Ct));
        audit.Should().ContainSingle().Which.Metadata!["reason"].ToString().Should().Be("passkey_invalid");
    }

    // Proof: lockout, recorded session facts, sessions ended on add, and removal.

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_and_the_sixth_try_is_refused_even_with_the_right_password()
    {
        var person = await PersonAsync();
        var token = await TokenAsync(person);

        // A client of its own for each try, so the per-address auth limit is not what refuses them.
        for (var i = 0; i < AccountLockout.MaxFailedAttempts; i++)
        {
            using var guess = Client(person.Slug, token);
            var wrong = await StartRegistrationAsync(guess, password: $"guess {i}");
            wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await wrong.Content.ReadAsStringAsync(Ct)).Should().Contain(PasskeyProof.PasswordMessage);
        }

        using var client = Client(person.Slug, token);
        var right = await StartRegistrationAsync(client);

        right.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await right.Content.ReadAsStringAsync(Ct)).Should().Contain("Account is locked");
        (await InSessionAsync(s => s.LoadAsync<User>(person.UserId, Ct)))!.LockoutUntil.Should().BeAfter(DateTime.UtcNow);
        (await InSessionAsync(s => s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
        var audit = await InSessionAsync(async s => await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct));
        audit.Select(a => a.Action).Should().Contain("auth.account.locked");
        audit.Where(a => a.Action == "auth.passkey.registration_refused").Should().HaveCount(AccountLockout.MaxFailedAttempts + 1);
    }

    [Fact]
    public async Task A_locked_account_cannot_register_or_remove_a_passkey()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == person.UserId, Ct))).Id;
        // The registration above leaves its spent challenge; the locked start must add none.
        var challengesBefore = await InSessionAsync(s => s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct));
        await InSessionAsync(async s =>
        {
            var user = await s.LoadAsync<User>(person.UserId, Ct);
            user!.LockoutUntil = DateTime.UtcNow.AddMinutes(10);
            s.Store(user);
            return true;
        });
        var token = await TokenAsync(person);
        using var registering = Client(person.Slug, token);
        using var removing = Client(person.Slug, token);

        var start = await StartRegistrationAsync(registering);
        var delete = await DeletePasskeyAsync(removing, id);

        start.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await start.Content.ReadAsStringAsync(Ct)).Should().Contain("Account is locked");
        delete.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await InSessionAsync(s => s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(challengesBefore);
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(1);
    }

    [Fact]
    public async Task A_session_with_no_recorded_sign_in_method_or_start_does_not_count_even_when_refreshed()
    {
        var person = await PersonWithNoPasswordAsync();
        var recent = DateTime.UtcNow.AddMinutes(-1);

        // The control: the same refresh of a session that recorded both counts.
        using var recorded = Client(person.Slug, await RefreshedTokenAsync(person, Guid.NewGuid(), recent, "code"));
        (await StartRegistrationAsync(recorded, password: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var tokens = new Dictionary<string, string>
        {
            ["no method"] = await TokenForSessionAsync(person, recent, method: null),
            ["no start"] = await TokenForSessionAsync(person, startedAt: null),
            ["no method, refreshed"] = await RefreshedTokenAsync(person, Guid.NewGuid(), recent, method: null),
            ["no start, refreshed"] = await RefreshedTokenAsync(person, Guid.NewGuid(), startedAt: null, method: "code"),
            ["from before sessions, refreshed"] = await RefreshedTokenAsync(person, sessionId: null, startedAt: null, method: null),
        };

        tokens.Should().HaveCount(5);
        foreach (var (name, token) in tokens)
        {
            using var client = Client(person.Slug, token);
            var response = await StartRegistrationAsync(client, password: null);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, name);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(PasskeyProof.RecentSignInMessage, name);
        }
    }

    [Fact]
    public async Task A_refresh_keeps_the_original_start_so_an_old_session_refreshed_now_does_not_count()
    {
        var person = await PersonWithNoPasswordAsync();
        var sessionId = Guid.NewGuid();

        using var client = Client(person.Slug, await RefreshedTokenAsync(person, sessionId, DateTime.UtcNow.AddMinutes(-30), "code"));
        var response = await StartRegistrationAsync(client, password: null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var rows = await InSessionAsync(async s => await s.Query<RefreshToken>().Where(t => t.SessionId == sessionId).ToListAsync(Ct));
        rows.Should().HaveCount(2, "the stored row and the one the refresh made");
        rows.Should().OnlyContain(r => r.SessionStartedAt < DateTime.UtcNow.AddMinutes(-29));
    }

    [Fact]
    public async Task Adding_a_passkey_ends_the_other_sessions_and_keeps_the_current_one()
    {
        var person = await PersonAsync();
        var current = Guid.NewGuid();
        var other = Guid.NewGuid();
        var currentToken = await TokenForSessionAsync(person, current, DateTime.UtcNow.AddMinutes(-1), "password");
        var otherToken = await TokenForSessionAsync(person, other, DateTime.UtcNow.AddMinutes(-1), "password");
        using (var before = Client(person.Slug, otherToken))
        {
            (await before.GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the other session works until the add");
        }

        using var key = await RegisterAsync(person, token: currentToken);

        var rows = await InSessionAsync(async s => await s.Query<RefreshToken>().Where(t => t.UserId == person.UserId).ToListAsync(Ct));
        rows.Should().HaveCount(2);
        rows.Single(r => r.SessionId == other).IsRevoked.Should().BeTrue();
        rows.Single(r => r.SessionId == current).IsRevoked.Should().BeFalse();
        using var otherClient = Client(person.Slug, otherToken);
        using var currentClient = Client(person.Slug, currentToken);
        (await otherClient.GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await currentClient.GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();
        mail.Messages.Should().ContainSingle(m => m.To == $"pk-{person.UserId:N}@example.com" && m.Subject.Contains("added"))
            .Which.Body.Should().Contain("other devices have been signed out");
    }

    [Fact]
    public async Task Removing_a_passkey_without_proof_is_refused_and_audited_and_with_proof_it_works_and_mails_the_owner()
    {
        var person = await PersonAsync();
        using var key = await RegisterAsync(person);
        var id = (await InSessionAsync(s => s.Query<PasskeyCredential>().SingleAsync(c => c.UserId == person.UserId, Ct))).Id;
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();
        var to = $"pk-{person.UserId:N}@example.com";
        var token = await TokenAsync(person);
        using var client = Client(person.Slug, token);

        var none = await DeletePasskeyAsync(client, id, password: null);
        var wrong = await DeletePasskeyAsync(client, id, password: "not the password");

        none.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(1);
        mail.Messages.Should().NotContain(m => m.To == to && m.Subject.Contains("removed"));
        var refused = await InSessionAsync(async s => await s.Query<AuditEvent>()
            .Where(a => a.ActorUserId == person.UserId && a.Action == "auth.passkey.deletion_refused").ToListAsync(Ct));
        refused.Should().HaveCount(2);

        (await DeletePasskeyAsync(client, id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await InSessionAsync(s => s.Query<PasskeyCredential>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
        mail.Messages.Should().ContainSingle(m => m.To == to && m.Subject.Contains("removed"));
    }

    [Fact]
    public async Task Removing_passkeys_is_limited_by_the_auth_policy()
    {
        var person = await PersonAsync();
        using var client = Client(person.Slug, await TokenAsync(person));

        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            codes.Add((await DeletePasskeyAsync(client, Guid.NewGuid())).StatusCode);
        }

        codes.Take(5).Should().OnlyContain(c => c == HttpStatusCode.NotFound);
        codes[5].Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task TenantSignIn_answers_for_passkey_as_the_passkey_routes_do()
    {
        var named = await PersonAsync([TenantSignInPolicy.Password, TenantSignInPolicy.Passkey]);
        var suspended = await PersonAsync([TenantSignInPolicy.Password, TenantSignInPolicy.Passkey]);
        var empty = await PersonAsync([]);
        await InSessionAsync(async s =>
        {
            var tenant = await s.Query<Tenant>().FirstAsync(t => t.Slug == suspended.Slug, Ct);
            tenant.Status = TenantStatus.Suspended;
            s.Store(tenant);
            return true;
        });

        using (var scope = Host().Services.CreateScope())
        {
            var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
            (await TenantSignIn.AllowsAsync(query, named.Slug, TenantSignInPolicy.Passkey, Ct)).Should().BeTrue();
            (await TenantSignIn.AllowsAsync(query, suspended.Slug, TenantSignInPolicy.Passkey, Ct)).Should().BeFalse("the tenant is not active");
            (await TenantSignIn.AllowsAsync(query, empty.Slug, TenantSignInPolicy.Passkey, Ct)).Should().BeFalse("an empty list does not name it");
            (await TenantSignIn.AllowsAsync(query, "nobody-registered-this", "Passkey", Ct)).Should().BeFalse();
            (await TenantSignIn.AllowsAsync(query, Tenant.DefaultSlug, TenantSignInPolicy.Passkey, Ct)).Should().BeTrue("this host sets Passkeys:Enabled");
            (await TenantSignIn.AllowsAsync(query, "nobody-registered-this", TenantSignInPolicy.Password, Ct)).Should().BeTrue("other methods answer as before");
        }

        using var off = HostWith(("App:BaseUrl", Origin));
        using (var scope = off.Services.CreateScope())
        {
            var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
            (await TenantSignIn.AllowsAsync(query, Tenant.DefaultSlug, TenantSignInPolicy.Passkey, Ct)).Should().BeFalse("this host does not set Passkeys:Enabled");
            (await TenantSignIn.AllowsAsync(query, named.Slug, TenantSignInPolicy.Passkey, Ct)).Should().BeTrue();
        }

        using var unavailable = HostWith(("App:BaseUrl", "http://cms.example.com"));
        using (var scope = unavailable.Services.CreateScope())
        {
            var query = scope.ServiceProvider.GetRequiredService<IQuerySession>();
            (await TenantSignIn.AllowsAsync(query, named.Slug, TenantSignInPolicy.Passkey, Ct))
                .Should().BeFalse("plain http on a public host leaves passkeys unavailable, and the routes answer 503");
        }
    }
}
