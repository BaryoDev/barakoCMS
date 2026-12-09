using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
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
using Microsoft.IdentityModel.Tokens;
using OtpNet;
using Xunit;

namespace BarakoCMS.Tests.Features.Auth;

/// <summary>
/// A passkey as the answer to an MFA challenge (#854): a user who holds a passkey finishes a sign-in with
/// it instead of a code. The authenticator is a software one (<see cref="SoftwareAuthenticator"/>). The
/// "auth" limit is 5 requests per 15 minutes per client address, so each call takes an address of its own.
/// </summary>
[Collection("Integration1")]
public class PasskeyMfaTests
{
    private const string Origin = "https://passkeys-mfa.example.com";
    private const string RpId = "passkeys-mfa.example.com";
    private const string Password = "Passkey-Mfa-Pw-1!";
    private const string StartMfa = "/api/auth/mfa/passkey/start";
    private const string FinishMfa = "/api/auth/mfa/passkey/finish";

    private static readonly object HostGate = new();
    private static WebApplicationFactory<Program>? _host;
    private static int _ip;

    private readonly IntegrationTestFixture _fixture;

    public PasskeyMfaTests(IntegrationTestFixture fixture) => _fixture = fixture;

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
                        ["Passkeys:Enabled"] = "true",
                    }));
            });
        }
    }

    private HttpClient Client(string? tenant = null, string? bearer = null)
    {
        var client = Host().CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:855:{Interlocked.Increment(ref _ip):x}::1");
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

    /// <summary>A user with a password and a passkey, and TOTP enrolled once the passkey is in.</summary>
    private sealed record Person(Guid UserId, string Username, string Slug, string TotpSecret, SoftwareAuthenticator Key);

    private async Task<T> InSessionAsync<T>(Func<IServiceProvider, IDocumentSession, Task<T>> work)
    {
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var result = await work(scope.ServiceProvider, session);
        await session.SaveChangesAsync(Ct);
        return result;
    }

    private async Task<(Guid UserId, string Username, string Slug)> SeedUserAsync(string[]? methods, Guid? existing = null, string? slug = null)
    {
        return await InSessionAsync(async (_, s) =>
        {
            var userId = existing ?? Guid.NewGuid();
            var username = $"pm-{userId:N}";
            if (existing is null)
            {
                s.Store(new User
                {
                    Id = userId, Username = username, Email = $"{username}@example.com", PasswordHash = PasswordHashing.Hash(Password),
                });
            }

            if (methods is null)
            {
                return (userId, username, Tenant.DefaultSlug);
            }

            slug ??= $"pm-{Guid.NewGuid():N}"[..16];
            var role = new Role { Id = Guid.NewGuid(), Name = $"member-{Guid.NewGuid():N}"[..16], TenantSlug = slug };
            s.Store(role);
            s.Store(new Tenant
            {
                Id = Guid.NewGuid(), Slug = slug, Name = slug, SignIn = new TenantSignInPolicy { Methods = methods.ToList() },
            });
            s.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = slug, Status = MembershipStatus.Active, RoleIds = [role.Id],
            });
            return (userId, username, slug);
        });
    }

    private async Task<string> AccessTokenAsync(Guid userId, string slug) =>
        await InSessionAsync(async (sp, s) =>
        {
            var user = await s.LoadAsync<User>(userId, Ct);
            var issued = await sp.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(user!, slug, ct: Ct);
            issued.Allowed.Should().BeTrue();
            return issued.Token;
        });

    /// <summary>Registers one passkey for the user, proving ownership with the password, before MFA is enrolled.</summary>
    private async Task<SoftwareAuthenticator> RegisterPasskeyAsync(Guid userId, string slug, string name = "laptop")
    {
        var key = new SoftwareAuthenticator();
        using var client = Client(slug, await AccessTokenAsync(userId, slug));
        var start = await client.PostAsJsonAsync("/api/auth/passkeys/register/start", new { currentPassword = Password }, Ct);
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync(Ct));
        var options = (await start.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("options");

        var finish = await client.PostAsJsonAsync(
            "/api/auth/passkeys/register/finish", new { name, credential = key.Create(options, Origin, RpId) }, Ct);

        finish.StatusCode.Should().Be(HttpStatusCode.Created, await finish.Content.ReadAsStringAsync(Ct));
        return key;
    }

    private async Task<string> EnrollTotpAsync(Guid userId) =>
        await InSessionAsync(async (sp, s) =>
        {
            var user = await s.LoadAsync<User>(userId, Ct);
            var mfa = sp.GetRequiredService<IMfaService>();
            var (secret, _) = await mfa.BeginSetupAsync(user!, Ct);
            var recovery = await mfa.ConfirmSetupAsync(userId, new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp(), Ct);
            recovery.Should().NotBeNull("the code was right");
            return secret;
        });

    private async Task<Person> PersonAsync(bool withPasskey = true, string[]? methods = null)
    {
        var (userId, username, slug) = await SeedUserAsync(methods);
        var key = withPasskey ? await RegisterPasskeyAsync(userId, slug) : new SoftwareAuthenticator();
        return new Person(userId, username, slug, await EnrollTotpAsync(userId), key);
    }

    private sealed record Pending(string Token, string[] Methods);

    /// <summary>The first step: the password, which answers with an MFA challenge.</summary>
    private async Task<Pending> PasswordFirstAsync(Person person)
    {
        using var client = Client(person.Slug);
        var response = await client.PostAsJsonAsync("/api/auth/login", new { username = person.Username, password = Password }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("requiresMfa").GetBoolean().Should().BeTrue();
        return new Pending(
            body.GetProperty("mfaChallengeToken").GetString()!,
            body.GetProperty("mfaMethods").EnumerateArray().Select(m => m.GetString()!).ToArray());
    }

    private async Task<HttpResponseMessage> StartAsync(Person person, string token)
    {
        using var client = Client(person.Slug);
        return await client.PostAsJsonAsync(StartMfa, new { challengeToken = token }, Ct);
    }

    private async Task<JsonElement> OptionsAsync(Person person, string token)
    {
        var start = await StartAsync(person, token);
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync(Ct));
        return (await start.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("options");
    }

    private async Task<HttpResponseMessage> FinishAsync(Person person, string token, JsonElement credential)
    {
        using var client = Client(person.Slug);
        return await client.PostAsJsonAsync(FinishMfa, new { challengeToken = token, credential }, Ct);
    }

    private async Task<HttpResponseMessage> AnswerAsync(
        Person person, string token, uint signCount = 1, string origin = Origin, SoftwareAuthenticator? key = null)
    {
        var options = await OptionsAsync(person, token);
        return await FinishAsync(person, token, (key ?? person.Key).Get(options, origin, RpId, signCount));
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync(Ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, raw);
        raw.Should().NotContain("\"token\"").And.NotContain("refreshToken");
    }

    private Task<User> UserAsync(Guid id) => InSessionAsync(async (_, s) => (await s.LoadAsync<User>(id, Ct))!);

    [Fact]
    public async Task A_user_with_TOTP_and_a_passkey_completes_MFA_with_the_passkey_and_gets_the_tokens_a_code_gets()
    {
        var person = await PersonAsync();
        var byPasskey = await PasswordFirstAsync(person);
        byPasskey.Methods.Should().Equal("totp", "passkey");

        var response = await AnswerAsync(person, byPasskey.Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        var passkeyBody = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

        var byCode = await PasswordFirstAsync(person);
        using var codeClient = Client(person.Slug);
        var codeResponse = await codeClient.PostAsJsonAsync(
            "/api/auth/mfa/verify",
            new { challengeToken = byCode.Token, code = new Totp(Base32Encoding.ToBytes(person.TotpSecret)).ComputeTotp() }, Ct);
        codeResponse.StatusCode.Should().Be(HttpStatusCode.OK, await codeResponse.Content.ReadAsStringAsync(Ct));
        var codeBody = await codeResponse.Content.ReadFromJsonAsync<JsonElement>(Ct);

        passkeyBody.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(codeBody.EnumerateObject().Select(p => p.Name));
        var handler = new JwtSecurityTokenHandler();
        var passkeyClaims = handler.ReadJwtToken(passkeyBody.GetProperty("token").GetString()).Claims.Select(c => c.Type).Distinct().Order();
        var codeClaims = handler.ReadJwtToken(codeBody.GetProperty("token").GetString()).Claims.Select(c => c.Type).Distinct().Order();
        passkeyClaims.Should().Equal(codeClaims);
        passkeyBody.GetProperty("refreshToken").GetString().Should().NotBeNullOrEmpty();

        using var signedIn = Client(person.Slug, passkeyBody.GetProperty("token").GetString());
        (await signedIn.GetAsync("/api/auth/mfa/status", Ct)).StatusCode.Should().Be(HttpStatusCode.OK, "the token it returned is a working one");
    }

    [Fact]
    public async Task The_session_and_the_audit_record_say_the_second_factor_was_a_passkey()
    {
        var person = await PersonAsync();
        var pending = await PasswordFirstAsync(person);

        (await AnswerAsync(person, pending.Token)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await InSessionAsync(async (_, s) => (await s.Query<RefreshToken>().Where(r => r.UserId == person.UserId).ToListAsync(Ct)).ToList());
        rows.Should().ContainSingle().Which.SignInMethod.Should().Be("password+mfa:passkey");
        var audit = await InSessionAsync(async (_, s) => (await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct)).ToList());
        var succeeded = audit.Where(a => a.Action == "auth.mfa.succeeded").ToList();
        succeeded.Should().ContainSingle();
        succeeded[0].Metadata!["method"].ToString().Should().Be("passkey");
    }

    [Fact]
    public async Task The_options_name_only_that_users_credentials()
    {
        var person = await PersonAsync();
        var second = await RegisterSecondPasskeyAsync(person);
        var other = await PersonAsync();
        var pending = await PasswordFirstAsync(person);

        var options = await OptionsAsync(person, pending.Token);

        var listed = options.GetProperty("allowCredentials").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToList();
        listed.Should().HaveCount(2);
        listed.Should().BeEquivalentTo([SoftwareAuthenticator.Encode(person.Key.CredentialId), SoftwareAuthenticator.Encode(second.CredentialId)]);
        listed.Should().NotContain(SoftwareAuthenticator.Encode(other.Key.CredentialId));
    }

    /// <summary>A second passkey, registered with a step-up token since MFA is enrolled by now.</summary>
    private async Task<SoftwareAuthenticator> RegisterSecondPasskeyAsync(Person person)
    {
        var key = new SoftwareAuthenticator();
        var stepUp = await InSessionAsync((sp, _) => Task.FromResult(
            StepUpToken.Create(sp.GetRequiredService<IJwtMinter>(), sp.GetRequiredService<IConfiguration>(), person.UserId).Token));
        using var client = Client(person.Slug, await AccessTokenAsync(person.UserId, person.Slug));
        client.DefaultRequestHeaders.Add("X-Step-Up", stepUp);
        var start = await client.PostAsJsonAsync("/api/auth/passkeys/register/start", new { }, Ct);
        start.StatusCode.Should().Be(HttpStatusCode.OK, await start.Content.ReadAsStringAsync(Ct));
        var options = (await start.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("options");
        var finish = await client.PostAsJsonAsync(
            "/api/auth/passkeys/register/finish", new { name = "phone", credential = key.Create(options, Origin, RpId) }, Ct);
        finish.StatusCode.Should().Be(HttpStatusCode.Created, await finish.Content.ReadAsStringAsync(Ct));
        return key;
    }

    [Fact]
    public async Task Another_users_passkey_is_refused_and_counts_as_a_wrong_code()
    {
        var person = await PersonAsync();
        var other = await PersonAsync();
        var pending = await PasswordFirstAsync(person);

        var response = await AnswerAsync(person, pending.Token, key: other.Key);

        await ShouldBeRefusedAsync(response);
        (await UserAsync(person.UserId)).FailedLoginAttempts.Should().Be(1);
    }

    [Fact]
    public async Task A_replayed_challenge_is_refused()
    {
        var person = await PersonAsync();
        var pending = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, pending.Token);
        var credential = person.Key.Get(options, Origin, RpId, signCount: 1);

        var first = await FinishAsync(person, pending.Token, credential);
        var second = await FinishAsync(person, pending.Token, credential);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        await ShouldBeRefusedAsync(second);
    }

    [Fact]
    public async Task An_expired_challenge_is_refused()
    {
        var person = await PersonAsync();
        var pending = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, pending.Token);
        var id = ChallengeId(options);
        await InSessionAsync(async (_, s) =>
        {
            var row = await s.LoadAsync<PasskeyChallenge>(id, Ct);
            row!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            s.Store(row);
            return true;
        });

        var response = await FinishAsync(person, pending.Token, person.Key.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task A_challenge_started_for_one_pending_sign_in_cannot_finish_another()
    {
        var person = await PersonAsync();
        var first = await PasswordFirstAsync(person);
        // The same user, a second pending sign-in that began some other way: a different token.
        var second = await InSessionAsync((sp, _) => Task.FromResult(sp.GetRequiredService<IMfaService>().CreateChallengeToken(person.UserId, "code")));
        second.Should().NotBe(first.Token);
        var options = await OptionsAsync(person, first.Token);

        var crossed = await FinishAsync(person, second, person.Key.Get(options, Origin, RpId, signCount: 1));
        var own = await FinishAsync(person, first.Token, person.Key.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(crossed);
        own.StatusCode.Should().Be(HttpStatusCode.OK, "the refused finish did not spend the challenge it did not own");
        (await UserAsync(person.UserId)).FailedLoginAttempts.Should().Be(0, "a challenge nobody holds is not a guess");
    }

    [Fact]
    public async Task A_challenge_for_one_user_cannot_finish_another_users_sign_in()
    {
        var person = await PersonAsync();
        var other = await PersonAsync();
        var theirs = await PasswordFirstAsync(other);
        var mine = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, mine.Token);

        var response = await FinishAsync(other, theirs.Token, person.Key.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task Failed_assertions_count_toward_the_lock_and_a_locked_account_is_refused()
    {
        var person = await PersonAsync();
        var pending = await PasswordFirstAsync(person);
        var held = await OptionsAsync(person, pending.Token);

        for (var i = 0; i < AccountLockout.MaxFailedAttempts; i++)
        {
            await ShouldBeRefusedAsync(await AnswerAsync(person, pending.Token, origin: "https://evil.example.com"));
        }

        var user = await UserAsync(person.UserId);
        user.LockoutUntil.Should().BeAfter(DateTime.UtcNow);
        var audit = await InSessionAsync(async (_, s) => (await s.Query<AuditEvent>().Where(a => a.ActorUserId == person.UserId).ToListAsync(Ct)).ToList());
        audit.Count(a => a.Action == "auth.mfa.failed").Should().Be(AccountLockout.MaxFailedAttempts);
        audit.Should().Contain(a => a.Action == "auth.account.locked");

        var good = await FinishAsync(person, pending.Token, person.Key.Get(held, Origin, RpId, signCount: 1));
        var restart = await StartAsync(person, pending.Token);

        (await good.Content.ReadAsStringAsync(Ct)).Should().Contain("Account is locked").And.NotContain("refreshToken");
        (await restart.Content.ReadAsStringAsync(Ct)).Should().Contain("Account is locked");
        good.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_counter_that_does_not_move_forward_is_refused_and_counted()
    {
        var person = await PersonAsync();
        var pending = await PasswordFirstAsync(person);
        (await AnswerAsync(person, pending.Token, signCount: 5)).StatusCode.Should().Be(HttpStatusCode.OK);

        var copied = await AnswerAsync(person, pending.Token, signCount: 5);

        await ShouldBeRefusedAsync(copied);
        (await UserAsync(person.UserId)).FailedLoginAttempts.Should().Be(1);
    }

    [Fact]
    public async Task A_tenant_where_passkeys_are_unavailable_offers_only_a_code_and_refuses_the_passkey_routes()
    {
        var person = await PersonAsync(methods: ["password", "passkey"]);
        (await PasswordFirstAsync(person)).Methods.Should().Equal("totp", "passkey");
        await InSessionAsync(async (_, s) =>
        {
            var tenant = await s.Query<Tenant>().FirstAsync(t => t.Slug == person.Slug, Ct);
            tenant.SignIn.Methods = ["password"];
            s.Store(tenant);
            return true;
        });

        var pending = await PasswordFirstAsync(person);
        var start = await StartAsync(person, pending.Token);
        var finish = await FinishAsync(person, pending.Token, JsonSerializer.SerializeToElement(new { }));

        pending.Methods.Should().Equal("totp");
        start.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        finish.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_user_with_no_passkey_is_not_offered_it()
    {
        var person = await PersonAsync(withPasskey: false);

        var pending = await PasswordFirstAsync(person);
        var start = await StartAsync(person, pending.Token);

        pending.Methods.Should().Equal("totp");
        start.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await start.Content.ReadAsStringAsync(Ct)).Should().Contain(MfaFactors.NoPasskeyMessage);
        (await InSessionAsync(async (_, s) => await s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId, Ct))).Should().Be(0);
    }

    /// <summary>The MFA challenge token a passkey sign-in answers with, whose first factor is the passkey.</summary>
    private async Task<string> PasskeyFirstAsync(Person person)
    {
        using var client = Client(person.Slug);
        var options = (await (await client.PostAsync("/api/auth/passkeys/sign-in/start", null, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("options");
        using var finishClient = Client(person.Slug);
        var signIn = await finishClient.PostAsJsonAsync(
            "/api/auth/passkeys/sign-in/finish", new { credential = person.Key.Get(options, Origin, RpId, signCount: 1) }, Ct);
        var body = await signIn.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("requiresMfa").GetBoolean().Should().BeTrue();
        body.GetProperty("mfaMethods").EnumerateArray().Select(m => m.GetString()).Should().Equal("totp");
        return body.GetProperty("mfaChallengeToken").GetString()!;
    }

    [Fact]
    public async Task A_passkey_that_signed_in_cannot_also_be_the_second_factor()
    {
        var person = await PersonAsync();
        var token = await PasskeyFirstAsync(person);

        var start = await StartAsync(person, token);

        start.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await start.Content.ReadAsStringAsync(Ct)).Should().Contain(MfaFactors.SamePasskeyMessage);
        var challenges = await InSessionAsync(async (_, s) => await s.Query<PasskeyChallenge>().CountAsync(c => c.UserId == person.UserId && c.Purpose == PasskeyChallenge.MfaPurpose, Ct));
        challenges.Should().Be(0);
    }

    [Fact]
    public async Task A_finish_refuses_a_passkey_first_token_even_with_a_live_challenge_bound_to_it()
    {
        var person = await PersonAsync();
        var passkeyFirst = await PasskeyFirstAsync(person);
        var normal = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, normal.Token);
        // The start route will not stage this, so the row is bound by hand.
        await RebindAsync(options, passkeyFirst);

        var response = await FinishAsync(person, passkeyFirst, person.Key.Get(options, Origin, RpId, signCount: 2));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var raw = await response.Content.ReadAsStringAsync(Ct);
        raw.Should().Contain(MfaFactors.SamePasskeyMessage).And.NotContain("refreshToken");
        (await InSessionAsync(async (_, s) => (await s.LoadAsync<PasskeyChallenge>(ChallengeId(options), Ct))!.Consumed)).Should().BeFalse();
    }

    private static string ChallengeId(JsonElement options) =>
        Convert.ToHexStringLower(SHA256.HashData(SoftwareAuthenticator.Decode(options.GetProperty("challenge").GetString()!)));

    /// <summary>Ties a staged passkey challenge to another MFA challenge token, as a start for that token would have.</summary>
    private async Task RebindAsync(JsonElement options, string token) =>
        await InSessionAsync(async (_, s) =>
        {
            var row = await s.LoadAsync<PasskeyChallenge>(ChallengeId(options), Ct);
            row!.Binding = PasskeyChallenges.BindingFor(token);
            s.Store(row);
            return true;
        });

    /// <summary>A user in tenant A with a passkey there and another in tenant B, and TOTP enrolled.</summary>
    private async Task<(Person InA, string SlugB, SoftwareAuthenticator KeyB)> TwoTenantsAsync()
    {
        var a = await SeedUserAsync(["password", "passkey"]);
        var b = await SeedUserAsync(["password", "passkey"], a.UserId);
        var keyA = await RegisterPasskeyAsync(a.UserId, a.Slug);
        var keyB = await RegisterPasskeyAsync(a.UserId, b.Slug);
        var secret = await EnrollTotpAsync(a.UserId);
        return (new Person(a.UserId, a.Username, a.Slug, secret, keyA), b.Slug, keyB);
    }

    [Fact]
    public async Task A_token_from_one_tenant_is_refused_at_another_on_all_three_routes_and_works_at_its_own()
    {
        var (person, slugB, _) = await TwoTenantsAsync();
        var elsewhere = person with { Slug = slugB };
        var pending = await PasswordFirstAsync(person);

        using var verifyClient = Client(slugB);
        var verify = await verifyClient.PostAsJsonAsync(
            "/api/auth/mfa/verify",
            new { challengeToken = pending.Token, code = new Totp(Base32Encoding.ToBytes(person.TotpSecret)).ComputeTotp() }, Ct);
        var start = await StartAsync(elsewhere, pending.Token);
        var finish = await FinishAsync(elsewhere, pending.Token, JsonSerializer.SerializeToElement(new { }));

        foreach (var response in new[] { verify, start, finish })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var raw = await response.Content.ReadAsStringAsync(Ct);
            raw.Should().Contain(MfaFactors.ExpiredMessage).And.NotContain("refreshToken");
        }

        (await AnswerAsync(person, pending.Token)).StatusCode.Should().Be(HttpStatusCode.OK, "the tenant it names still takes it");
    }

    [Fact]
    public async Task A_credential_of_the_same_user_in_another_tenant_is_refused()
    {
        var (person, _, keyB) = await TwoTenantsAsync();
        var pending = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, pending.Token);
        options.GetProperty("allowCredentials").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("id").GetString().Should().Be(SoftwareAuthenticator.Encode(person.Key.CredentialId));

        var response = await FinishAsync(person, pending.Token, keyB.Get(options, Origin, RpId, signCount: 1));

        await ShouldBeRefusedAsync(response);
        (await UserAsync(person.UserId)).FailedLoginAttempts.Should().Be(1);
    }

    /// <summary>A token that was good for its five minutes and is not now, signed as the host signs them.</summary>
    private string ExpiredToken(Person person)
    {
        var config = Host().Services.GetRequiredService<IConfiguration>();
        var key = new SymmetricSecurityKey(JwtKeySource.Bytes(config["JWT:Key"]!));
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(
            config["JWT:Issuer"], config["JWT:Audience"] + ":mfa",
            [
                new Claim("purpose", "mfa"), new Claim("mfauid", person.UserId.ToString()),
                new Claim("mfafactor", "password"), new Claim("mfatenant", person.Slug),
            ],
            notBefore: now.AddMinutes(-20), expires: now.AddMinutes(-10),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task An_MFA_token_that_expired_between_start_and_finish_is_refused_at_finish()
    {
        var person = await PersonAsync();
        var live = await PasswordFirstAsync(person);
        var options = await OptionsAsync(person, live.Token);
        // The start ran while the token was good: bind its challenge to the token as it was.
        var expired = ExpiredToken(person);
        await RebindAsync(options, expired);

        var response = await FinishAsync(person, expired, person.Key.Get(options, Origin, RpId, signCount: 1));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain(MfaFactors.ExpiredMessage).And.NotContain("refreshToken");
        (await InSessionAsync(async (_, s) => (await s.LoadAsync<PasskeyChallenge>(ChallengeId(options), Ct))!.Consumed)).Should().BeFalse();
    }

    [Fact]
    public async Task An_external_grant_on_the_MFA_token_is_spent_once()
    {
        var a = await SeedUserAsync(["password", "passkey"]);
        var key = await RegisterPasskeyAsync(a.UserId, a.Slug);
        var person = new Person(a.UserId, a.Username, a.Slug, await EnrollTotpAsync(a.UserId), key);
        var granted = await InSessionAsync(async (_, s) =>
        {
            var role = new Role { Id = Guid.NewGuid(), Name = $"granted-{Guid.NewGuid():N}"[..16], TenantSlug = a.Slug };
            s.Store(role);
            return await Task.FromResult(role.Id);
        });
        var token = await InSessionAsync((sp, _) => Task.FromResult(
            sp.GetRequiredService<IMfaService>().CreateChallengeToken(a.UserId, "social:github", a.Slug, "github", new List<Guid> { granted })));

        (await AnswerAsync(person, token)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await RolesAsync(person)).Should().Contain(granted, "the first finish grants what the token carries");
        await InSessionAsync(async (_, s) =>
        {
            var membership = await s.Query<Membership>().FirstAsync(m => m.UserId == person.UserId && m.TenantSlug == person.Slug, Ct);
            membership.RoleIds = membership.RoleIds!.Where(r => r != granted).ToList();
            s.Store(membership);
            return true;
        });

        var again = await AnswerAsync(person, token, signCount: 2);
        using var verifyClient = Client(person.Slug);
        var byCode = await verifyClient.PostAsJsonAsync(
            "/api/auth/mfa/verify",
            new { challengeToken = token, code = new Totp(Base32Encoding.ToBytes(person.TotpSecret)).ComputeTotp() }, Ct);

        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync(Ct));
        byCode.StatusCode.Should().Be(HttpStatusCode.OK, await byCode.Content.ReadAsStringAsync(Ct));
        (await RolesAsync(person)).Should().NotContain(granted, "the grant was spent, so a second answer with the same token grants nothing");
        (await InSessionAsync(async (_, s) =>
            await s.Query<RevokedToken>().CountAsync(r => r.UserId == person.UserId && r.Reason == "mfa_grant_spent", Ct))).Should().Be(1);
    }

    private Task<List<Guid>> RolesAsync(Person person) =>
        InSessionAsync(async (_, s) =>
            (await s.Query<Membership>().FirstAsync(m => m.UserId == person.UserId && m.TenantSlug == person.Slug, Ct)).RoleIds!.ToList());
}
