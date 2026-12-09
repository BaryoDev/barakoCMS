using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
/// An administrator lists and removes another user's passkeys (#854), for someone who lost a device.
/// The checks are those of the admin MFA reset: manage_users from a global role, not on yourself, not on
/// a platform role unless SuperAdmin, and the target belongs to the caller's tenant.
/// </summary>
[Collection("Integration2")]
public class AdminPasskeyTests
{
    private const string Origin = "https://passkeys.example.com";
    private const string RpId = "passkeys.example.com";
    private const string Password = "Passkey-Test-Pw-1!";
    private const string Reason = "lost the phone";

    private static readonly object HostGate = new();
    private static WebApplicationFactory<Program>? _host;
    private static int _ip;

    private readonly IntegrationTestFixture _fixture;

    public AdminPasskeyTests(IntegrationTestFixture fixture) => _fixture = fixture;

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
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:8541:{Interlocked.Increment(ref _ip):x}::1");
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

    private async Task<HttpClient> AdminAsync(string? tenant = null) =>
        Client(tenant, await _fixture.StoredUserTokenAsync("SuperAdmin"));

    private HttpClient As(Guid userId, string? tenant = null) =>
        Client(tenant, _fixture.CreateToken([], userId.ToString()));

    private async Task<Guid> AdminIdAsync() =>
        Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(await _fixture.StoredUserTokenAsync("SuperAdmin"))
            .Claims.First(c => c.Type == "UserId").Value);

    private async Task<T> InSessionAsync<T>(Func<IDocumentSession, Task<T>> work)
    {
        using var scope = Host().Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var result = await work(session);
        await session.SaveChangesAsync(Ct);
        return result;
    }

    private async Task<Guid> StoreUserAsync(params Guid[] roleIds) => await InSessionAsync(s =>
    {
        var id = Guid.NewGuid();
        s.Store(new User
        {
            Id = id,
            Username = $"apk-{id:N}",
            Email = $"apk-{id:N}@example.com",
            PasswordHash = PasswordHashing.Hash(Password),
            RoleIds = [.. roleIds],
        });
        return Task.FromResult(id);
    });

    private Task<Guid> StoreCapabilityRoleAsync(params string[] capabilities) => InSessionAsync(s =>
    {
        var id = Guid.NewGuid();
        s.Store(new Role { Id = id, Name = $"cap-{Guid.NewGuid():N}"[..20], SystemCapabilities = [.. capabilities] });
        return Task.FromResult(id);
    });

    private Task<string> StoreTenantWithMembersAsync(params Guid[] members) => InSessionAsync(s =>
    {
        var slug = $"apk-{Guid.NewGuid():N}"[..16];
        s.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
        foreach (var member in members)
        {
            s.Store(new Membership { Id = Guid.NewGuid(), UserId = member, TenantSlug = slug, Status = MembershipStatus.Active });
        }

        return Task.FromResult(slug);
    });

    private Task<PasskeyCredential> StorePasskeyAsync(Guid userId, string name = "laptop", string slug = Tenant.DefaultSlug, DateTime? createdAt = null) =>
        InSessionAsync(s =>
        {
            var row = new PasskeyCredential
            {
                CredentialId = Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=') + Guid.NewGuid().ToString("N"),
                PublicKey = "public-key-" + Guid.NewGuid().ToString("N"),
                UserId = userId,
                TenantSlug = slug,
                Name = name,
                Transports = ["internal"],
                CreatedAt = createdAt ?? DateTime.UtcNow,
            };
            s.Store(row);
            return Task.FromResult(row);
        });

    private Task<List<PasskeyCredential>> PasskeysOfAsync(Guid userId) =>
        InSessionAsync(async s => (await s.Query<PasskeyCredential>().Where(c => c.UserId == userId).ToListAsync(Ct)).ToList());

    private static Task<HttpResponseMessage> RemoveOneAsync(HttpClient client, Guid userId, Guid passkeyId, string? reason = Reason) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{userId}/passkeys/{passkeyId}")
        {
            Content = JsonContent.Create(new { reason }),
        }, Ct);

    private static Task<HttpResponseMessage> RemoveAllAsync(HttpClient client, Guid userId, string? reason = Reason) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{userId}/passkeys")
        {
            Content = JsonContent.Create(new { reason }),
        }, Ct);

    private static Task<HttpResponseMessage> ListAsync(HttpClient client, Guid userId) =>
        client.GetAsync($"/api/users/{userId}/passkeys", Ct);

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    [Fact]
    public async Task An_administrator_lists_a_users_passkeys_in_every_tenant_without_the_key()
    {
        var user = await StoreUserAsync();
        var other = await StoreTenantWithMembersAsync(user);
        var older = await StorePasskeyAsync(user, "old phone", createdAt: DateTime.UtcNow.AddDays(-3));
        var newer = await StorePasskeyAsync(user, "work laptop", other, createdAt: DateTime.UtcNow.AddDays(-1));

        var response = await ListAsync(await AdminAsync(), user);
        var raw = await response.Content.ReadAsStringAsync(Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, raw);
        var body = JsonDocument.Parse(raw).RootElement;
        body.GetProperty("totalItems").GetInt32().Should().Be(2);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        items.Should().HaveCount(2);
        items[0].GetProperty("id").GetGuid().Should().Be(newer.Id, "newest first");
        items[0].GetProperty("name").GetString().Should().Be("work laptop");
        items[0].GetProperty("tenant").GetString().Should().Be(other);
        items[0].TryGetProperty("createdAt", out _).Should().BeTrue();
        items[0].TryGetProperty("lastUsedAt", out _).Should().BeTrue();
        items[1].GetProperty("id").GetGuid().Should().Be(older.Id);
        items[1].GetProperty("tenant").GetString().Should().Be(Tenant.DefaultSlug);
        raw.Should().NotContain(older.CredentialId).And.NotContain(older.PublicKey).And.NotContain(newer.CredentialId);
    }

    [Fact]
    public async Task Listing_another_users_passkeys_does_not_show_a_third_users()
    {
        var user = await StoreUserAsync();
        var bystander = await StoreUserAsync();
        await StorePasskeyAsync(user, "mine");
        await StorePasskeyAsync(bystander, "not mine");

        var body = await BodyAsync(await ListAsync(await AdminAsync(), user));

        var names = body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();
        names.Should().Equal("mine");
    }

    [Fact]
    public async Task An_administrator_removes_one_passkey_and_the_others_stay()
    {
        var user = await StoreUserAsync();
        var gone = await StorePasskeyAsync(user, "lost phone");
        var kept = await StorePasskeyAsync(user, "work laptop");

        var response = await RemoveOneAsync(await AdminAsync(), user, gone.Id);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Ct));
        var left = await PasskeysOfAsync(user);
        left.Should().ContainSingle().Which.Id.Should().Be(kept.Id);
    }

    [Fact]
    public async Task An_administrator_removes_every_passkey_in_every_tenant_and_the_call_can_be_repeated()
    {
        var user = await StoreUserAsync();
        var other = await StoreTenantWithMembersAsync(user);
        var bystander = await StoreUserAsync();
        await StorePasskeyAsync(user, "one");
        await StorePasskeyAsync(user, "two", other);
        var theirs = await StorePasskeyAsync(bystander, "bystander");
        var admin = await AdminAsync();

        var first = await RemoveAllAsync(admin, user);
        var second = await RemoveAllAsync(admin, user);

        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync(Ct));
        (await BodyAsync(first)).GetProperty("removed").GetInt32().Should().Be(2);
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync(Ct));
        (await BodyAsync(second)).GetProperty("removed").GetInt32().Should().Be(0);
        (await PasskeysOfAsync(user)).Should().BeEmpty();
        (await PasskeysOfAsync(bystander)).Should().ContainSingle().Which.Id.Should().Be(theirs.Id);
    }

    [Fact]
    public async Task Without_a_token_every_route_answers_401()
    {
        var user = await StoreUserAsync();
        var row = await StorePasskeyAsync(user);
        var client = Client();

        (await ListAsync(client, user)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RemoveOneAsync(client, user, row.Id)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RemoveAllAsync(client, user)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await PasskeysOfAsync(user)).Should().HaveCount(1);
    }

    [Fact]
    public async Task A_user_cannot_use_the_routes_on_another_user()
    {
        var caller = await StoreUserAsync();
        var target = await StoreUserAsync();
        var row = await StorePasskeyAsync(target);
        var plain = Client(bearer: await _fixture.StoredUserTokenAsync("User"));

        (await ListAsync(plain, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveOneAsync(plain, target, row.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveAllAsync(plain, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ListAsync(As(caller), target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveAllAsync(As(caller), target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PasskeysOfAsync(target)).Should().ContainSingle("a refused call changes nothing");
    }

    [Fact]
    public async Task A_tenant_admin_whose_manage_users_comes_only_from_a_membership_is_refused()
    {
        var memberRole = await StoreCapabilityRoleAsync("manage_users");
        var caller = await StoreUserAsync();
        var target = await StoreUserAsync();
        var slug = await InSessionAsync(s =>
        {
            var slug = $"apk-{Guid.NewGuid():N}"[..16];
            s.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug });
            s.Store(new Membership { Id = Guid.NewGuid(), UserId = caller, TenantSlug = slug, Status = MembershipStatus.Active, RoleIds = [memberRole] });
            s.Store(new Membership { Id = Guid.NewGuid(), UserId = target, TenantSlug = slug, Status = MembershipStatus.Active });
            return Task.FromResult(slug);
        });
        var row = await StorePasskeyAsync(target, slug: slug);
        var client = As(caller, slug);

        var list = await ListAsync(client, target);
        var one = await RemoveOneAsync(client, target, row.Id);
        var all = await RemoveAllAsync(client, target);

        foreach (var response in new[] { list, one, all })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("not only through a tenant membership");
        }

        (await PasskeysOfAsync(target)).Should().ContainSingle("a refused call changes nothing");
    }

    [Fact]
    public async Task A_manager_of_users_who_is_not_a_SuperAdmin_cannot_act_on_a_SuperAdmin()
    {
        var caller = await StoreUserAsync(await StoreCapabilityRoleAsync("manage_users"));
        var target = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        var row = await StorePasskeyAsync(target);
        var client = As(caller);

        (await ListAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var one = await RemoveOneAsync(client, target, row.Id);
        (await RemoveAllAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        one.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await one.Content.ReadAsStringAsync(Ct)).Should().Contain("only a platform administrator (SuperAdmin)");
        (await PasskeysOfAsync(target)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_SuperAdmin_can_remove_another_SuperAdmins_passkeys()
    {
        var caller = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        var target = await StoreUserAsync(SystemRoles.SuperAdminRoleId);
        await StorePasskeyAsync(target);

        var response = await RemoveAllAsync(As(caller), target);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        (await PasskeysOfAsync(target)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_administrator_cannot_remove_their_own_passkeys_here()
    {
        var adminId = await AdminIdAsync();
        var admin = await AdminAsync();
        var row = await StorePasskeyAsync(adminId, "admin laptop");
        try
        {
            var one = await RemoveOneAsync(admin, adminId, row.Id);
            var all = await RemoveAllAsync(admin, adminId);

            foreach (var response in new[] { one, all })
            {
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("Use your own passkey settings");
            }

            (await PasskeysOfAsync(adminId)).Should().ContainSingle();
        }
        finally
        {
            await InSessionAsync(s =>
            {
                s.Delete<PasskeyCredential>(row.Id);
                return Task.FromResult(0);
            });
        }
    }

    [Fact]
    public async Task An_API_key_acting_as_an_administrator_is_refused()
    {
        var target = await StoreUserAsync();
        await StorePasskeyAsync(target);
        var secret = "bcms_" + Guid.NewGuid().ToString("N");
        var adminId = await AdminIdAsync();
        await InSessionAsync(s =>
        {
            s.Store(new ApiKey
            {
                Id = Guid.NewGuid(), Name = "passkey-admin", KeyHash = ApiKeyService.Hash(secret), Prefix = secret[..12],
                UserId = adminId, TenantSlug = Tenant.DefaultSlug, Scopes = ["content:read", "content:write"],
            });
            return Task.FromResult(0);
        });
        var client = Client(bearer: secret);

        (await ListAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveAllAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PasskeysOfAsync(target)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_unknown_user_a_user_outside_the_tenant_and_another_users_passkey_answer_404()
    {
        var inTenant = await StoreUserAsync();
        var outsider = await StoreUserAsync();
        var slug = await StoreTenantWithMembersAsync(inTenant);
        var outsidersKey = await StorePasskeyAsync(outsider);
        var insidersKey = await StorePasskeyAsync(inTenant, slug: slug);
        var admin = await AdminAsync(slug);

        (await ListAsync(admin, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RemoveAllAsync(admin, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(admin, outsider)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RemoveOneAsync(admin, outsider, outsidersKey.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await RemoveOneAsync(admin, inTenant, outsidersKey.Id)).StatusCode.Should().Be(HttpStatusCode.NotFound, "the passkey belongs to someone else");
        (await RemoveOneAsync(admin, inTenant, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await PasskeysOfAsync(outsider)).Should().ContainSingle();
        (await PasskeysOfAsync(inTenant)).Should().ContainSingle().Which.Id.Should().Be(insidersKey.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_missing_or_blank_reason_answers_400_and_changes_nothing(string? reason)
    {
        var user = await StoreUserAsync();
        var row = await StorePasskeyAsync(user);
        var admin = await AdminAsync();

        (await RemoveOneAsync(admin, user, row.Id, reason)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await RemoveAllAsync(admin, user, reason)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await PasskeysOfAsync(user)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_reason_over_500_characters_answers_400_and_500_is_accepted()
    {
        var user = await StoreUserAsync();
        await StorePasskeyAsync(user);
        var admin = await AdminAsync();

        var tooLong = await RemoveAllAsync(admin, user, new string('x', 501));
        var atLimit = await RemoveAllAsync(admin, user, new string('x', 500));

        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        atLimit.StatusCode.Should().Be(HttpStatusCode.OK, await atLimit.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_audit_row_names_the_administrator_the_user_the_passkey_and_the_reason()
    {
        var user = await StoreUserAsync();
        var row = await StorePasskeyAsync(user, "lost phone");
        var adminId = await AdminIdAsync();
        var reason = $"ticket {Guid.NewGuid():N}";

        (await RemoveOneAsync(await AdminAsync(), user, row.Id, reason)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var rows = await InSessionAsync(async s => (await s.Query<AuditEvent>()
            .Where(e => e.Action == "auth.passkey.removed_by_admin" && e.TargetId == user.ToString()).ToListAsync(Ct)).ToList());
        rows.Should().ContainSingle();
        rows[0].ActorUserId.Should().Be(adminId);
        rows[0].TargetType.Should().Be("User");
        rows[0].Metadata!["reason"].ToString().Should().Be(reason);
        rows[0].Metadata!["passkeyId"].ToString().Should().Be(row.Id.ToString());
        rows[0].Metadata!["name"].ToString().Should().Be("lost phone");
    }

    [Fact]
    public async Task Removing_all_writes_one_audit_row_per_passkey_and_a_refusal_writes_none()
    {
        var user = await StoreUserAsync();
        var refused = await StoreUserAsync();
        await StorePasskeyAsync(user, "one");
        await StorePasskeyAsync(user, "two");
        await StorePasskeyAsync(refused, "kept");

        (await RemoveAllAsync(As(refused), refused, "self")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveAllAsync(await AdminAsync(), user)).StatusCode.Should().Be(HttpStatusCode.OK);

        var removed = await InSessionAsync(async s => (await s.Query<AuditEvent>()
            .Where(e => e.Action == "auth.passkey.removed_by_admin" && e.TargetId == user.ToString()).ToListAsync(Ct)).ToList());
        removed.Select(r => r.Metadata!["name"].ToString()).Should().BeEquivalentTo("one", "two");
        (await InSessionAsync(s => s.Query<AuditEvent>()
            .CountAsync(e => e.Action == "auth.passkey.removed_by_admin" && e.TargetId == refused.ToString(), Ct))).Should().Be(0);
    }

    [Fact]
    public async Task The_owner_is_mailed_that_an_administrator_removed_the_passkey()
    {
        var user = await StoreUserAsync();
        var row = await StorePasskeyAsync(user, "work <laptop>");
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();
        var to = $"apk-{user:N}@example.com";

        (await RemoveOneAsync(await AdminAsync(), user, row.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var sent = mail.Messages.Should().ContainSingle(m => m.To == to && m.Subject.Contains("removed")).Subject;
        sent.Body.Should().Contain("by an administrator").And.Contain("work &lt;laptop&gt;");
    }

    [Fact]
    public async Task A_passkey_an_administrator_removed_can_no_longer_sign_in()
    {
        var (user, slug) = await PersonWithPasskeyTenantAsync();
        using var key = new SoftwareAuthenticator();
        await RegisterAsync(user, slug, key);
        (await SignInAsync(slug, key, 1)).StatusCode.Should().Be(HttpStatusCode.OK, "the control: it signs in until the administrator removes it");
        var row = (await PasskeysOfAsync(user)).Should().ContainSingle().Subject;

        (await RemoveOneAsync(await AdminAsync(slug), user, row.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var response = await SignInAsync(slug, key, 2);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadAsStringAsync(Ct)).Should().NotContain("refreshToken");
    }

    [Fact]
    public async Task Removing_all_stops_every_passkey_of_the_user_from_signing_in()
    {
        var (user, slug) = await PersonWithPasskeyTenantAsync();
        using var phone = new SoftwareAuthenticator();
        using var laptop = new SoftwareAuthenticator();
        await RegisterAsync(user, slug, phone, "phone");
        await RegisterAsync(user, slug, laptop, "laptop");
        (await SignInAsync(slug, laptop, 1)).StatusCode.Should().Be(HttpStatusCode.OK, "the control");

        (await RemoveAllAsync(await AdminAsync(slug), user)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SignInAsync(slug, phone, 1)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await SignInAsync(slug, laptop, 2)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<(string Token, string RefreshToken)> LoginAsync(Guid userId)
    {
        var username = $"apk-{userId:N}";
        using var client = Client();
        var res = await client.PostAsJsonAsync("/api/auth/login",
            new barakoCMS.Features.Auth.Login.Request { Username = username, Password = Password }, Ct);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync(Ct));
        var body = (await res.Content.ReadFromJsonAsync<barakoCMS.Features.Auth.Login.Response>(Ct))!;
        return (body.Token, body.RefreshToken);
    }

    private async Task<HttpStatusCode> RefreshAsync(string refreshToken)
    {
        using var client = Client();
        return (await client.PostAsJsonAsync("/api/auth/refresh",
            new barakoCMS.Features.Auth.Refresh.Request { RefreshToken = refreshToken }, Ct)).StatusCode;
    }

    [Fact]
    public async Task Removing_a_passkey_ends_the_users_sessions_and_refresh_tokens()
    {
        var user = await StoreUserAsync();
        var row = await StorePasskeyAsync(user);
        var (token, refresh) = await LoginAsync(user);
        (await Client(bearer: token).GetAsync("/api/auth/passkeys", Ct)).StatusCode
            .Should().Be(HttpStatusCode.OK, "the control: the session works until the removal");
        await Task.Delay(1100, Ct);

        (await RemoveOneAsync(await AdminAsync(), user, row.Id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await Client(bearer: token).GetAsync("/api/auth/passkeys", Ct)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshAsync(refresh)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Removing_all_ends_the_users_sessions_but_removing_none_revokes_nothing()
    {
        var withKey = await StoreUserAsync();
        var without = await StoreUserAsync();
        await StorePasskeyAsync(withKey);
        var (_, keptRefresh) = await LoginAsync(without);
        var (_, endedRefresh) = await LoginAsync(withKey);
        var admin = await AdminAsync();

        (await RemoveAllAsync(admin, without)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RemoveAllAsync(admin, withKey)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await RefreshAsync(keptRefresh)).Should().Be(HttpStatusCode.OK, "nothing was removed, so nothing was revoked");
        (await RefreshAsync(endedRefresh)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_refused_call_leaves_the_sessions_alone()
    {
        var user = await StoreUserAsync();
        await StorePasskeyAsync(user);
        var (_, refresh) = await LoginAsync(user);

        (await RemoveAllAsync(Client(bearer: await _fixture.StoredUserTokenAsync("User")), user)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);

        (await RefreshAsync(refresh)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Each_audit_row_is_written_in_the_log_of_the_tenant_the_passkey_was_registered_in()
    {
        var user = await StoreUserAsync();
        var other = await StoreTenantWithMembersAsync(user);
        await StorePasskeyAsync(user, "default key");
        await StorePasskeyAsync(user, "other key", other);

        (await RemoveAllAsync(await AdminAsync(), user)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await InSessionAsync(async s => (await s.Query<AuditEvent>()
            .Where(e => e.Action == "auth.passkey.removed_by_admin" && e.TargetId == user.ToString()).ToListAsync(Ct)).ToList());
        rows.Should().HaveCount(2);
        rows.Single(r => r.Metadata!["name"].ToString() == "other key").TenantSlug.Should().Be(other);
        rows.Single(r => r.Metadata!["name"].ToString() == "default key").TenantSlug.Should().Be(Tenant.DefaultSlug);
    }

    [Fact]
    public async Task A_remove_all_that_finds_nothing_is_audited_once_with_the_reason_and_a_count_of_zero()
    {
        var user = await StoreUserAsync();
        var reason = $"nothing here {Guid.NewGuid():N}";
        var adminId = await AdminIdAsync();

        (await RemoveAllAsync(await AdminAsync(), user, reason)).StatusCode.Should().Be(HttpStatusCode.OK);

        var rows = await InSessionAsync(async s => (await s.Query<AuditEvent>()
            .Where(e => e.Action == "auth.passkey.removed_by_admin" && e.TargetId == user.ToString()).ToListAsync(Ct)).ToList());
        rows.Should().ContainSingle();
        rows[0].ActorUserId.Should().Be(adminId);
        rows[0].Metadata!["reason"].ToString().Should().Be(reason);
        rows[0].Metadata!["removed"].ToString().Should().Be("0");
        rows[0].TenantSlug.Should().Be(Tenant.DefaultSlug, "a call that removes nothing is recorded under the request tenant");
    }

    [Fact]
    public async Task Removing_several_passkeys_mails_the_owner_once_with_the_names_and_never_the_reason()
    {
        var user = await StoreUserAsync();
        await StorePasskeyAsync(user, "phone <one>");
        await StorePasskeyAsync(user, "laptop");
        await StorePasskeyAsync(user, "yubikey");
        var reason = $"secret-reason-{Guid.NewGuid():N}";
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();
        var to = $"apk-{user:N}@example.com";

        (await RemoveAllAsync(await AdminAsync(), user, reason)).StatusCode.Should().Be(HttpStatusCode.OK);

        var sent = mail.Messages.Where(m => m.To == to).ToList();
        sent.Should().ContainSingle();
        sent[0].Body.Should().Contain("phone &lt;one&gt;").And.Contain("laptop").And.Contain("yubikey")
            .And.Contain("by an administrator").And.NotContain(reason);
        sent[0].Subject.Should().NotContain(reason);
    }

    [Fact]
    public async Task A_removal_that_finds_nothing_and_a_refused_call_send_no_email()
    {
        var user = await StoreUserAsync();
        var kept = await StoreUserAsync();
        await StorePasskeyAsync(kept);
        var mail = Host().Services.GetRequiredService<RecordingEmailService>();

        (await RemoveAllAsync(await AdminAsync(), user)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RemoveAllAsync(Client(bearer: await _fixture.StoredUserTokenAsync("User")), kept)).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);

        mail.Messages.Should().NotContain(m => m.To == $"apk-{user:N}@example.com" || m.To == $"apk-{kept:N}@example.com");
    }

    [Fact]
    public async Task A_SuperAdmin_scoped_to_one_tenant_lists_and_removes_a_passkey_registered_in_another()
    {
        var user = await StoreUserAsync();
        var a = await StoreTenantWithMembersAsync(user);
        var b = await StoreTenantWithMembersAsync(user);
        var inB = await StorePasskeyAsync(user, "b key", b);
        var admin = await AdminAsync(a);

        var list = await BodyAsync(await ListAsync(admin, user));
        var response = await RemoveOneAsync(admin, user, inB.Id);

        list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("tenant").GetString()).Should().Equal(b);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent, await response.Content.ReadAsStringAsync(Ct));
        (await PasskeysOfAsync(user)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_tenant_scoped_administrator_without_a_global_role_cannot_reach_a_passkey_in_another_tenant()
    {
        var memberRole = await StoreCapabilityRoleAsync("manage_users");
        var caller = await StoreUserAsync();
        var target = await StoreUserAsync();
        var a = await StoreTenantWithMembersAsync(target);
        var b = await StoreTenantWithMembersAsync(target);
        await InSessionAsync(s =>
        {
            s.Store(new Membership { Id = Guid.NewGuid(), UserId = caller, TenantSlug = a, Status = MembershipStatus.Active, RoleIds = [memberRole] });
            return Task.FromResult(0);
        });
        var row = await StorePasskeyAsync(target, "b key", b);
        var client = As(caller, a);

        (await ListAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveOneAsync(client, target, row.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PasskeysOfAsync(target)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_non_SuperAdmin_cannot_act_on_a_holder_of_a_platform_capability_role()
    {
        var caller = await StoreUserAsync(await StoreCapabilityRoleAsync("manage_users"));
        var target = await StoreUserAsync(await StoreCapabilityRoleAsync("manage_roles"));
        var row = await StorePasskeyAsync(target);
        var client = As(caller);

        (await ListAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveOneAsync(client, target, row.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveAllAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PasskeysOfAsync(target)).Should().ContainSingle();
    }

    [Fact]
    public async Task A_non_SuperAdmin_cannot_act_on_a_user_who_holds_a_platform_role_only_through_a_membership()
    {
        var caller = await StoreUserAsync(await StoreCapabilityRoleAsync("manage_users"));
        var target = await StoreUserAsync();
        var platformRole = await StoreCapabilityRoleAsync("manage_roles");
        await InSessionAsync(s =>
        {
            s.Store(new Membership
            {
                Id = Guid.NewGuid(), UserId = target, TenantSlug = $"apk-{Guid.NewGuid():N}"[..16],
                Status = MembershipStatus.Active, RoleIds = [platformRole],
            });
            return Task.FromResult(0);
        });
        var row = await StorePasskeyAsync(target);
        var client = As(caller);

        (await ListAsync(client, target)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await RemoveOneAsync(client, target, row.Id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PasskeysOfAsync(target)).Should().ContainSingle();
    }

    [Fact]
    public async Task An_administrator_can_list_their_own_passkeys_here()
    {
        var adminId = await AdminIdAsync();
        var row = await StorePasskeyAsync(adminId, "admin laptop");
        try
        {
            var response = await ListAsync(await AdminAsync(), adminId);

            response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            (await BodyAsync(response)).GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("id").GetGuid()).Should().Contain(row.Id);
        }
        finally
        {
            await InSessionAsync(s =>
            {
                s.Delete<PasskeyCredential>(row.Id);
                return Task.FromResult(0);
            });
        }
    }

    private async Task<(Guid User, string Slug)> PersonWithPasskeyTenantAsync()
    {
        var slug = $"apk-{Guid.NewGuid():N}"[..16];
        var user = await StoreUserAsync();
        await InSessionAsync(s =>
        {
            s.Store(new Tenant
            {
                Id = Guid.NewGuid(), Slug = slug, Name = slug,
                SignIn = new TenantSignInPolicy { Methods = ["password", "passkey"] },
            });
            s.Store(new Membership { Id = Guid.NewGuid(), UserId = user, TenantSlug = slug, Status = MembershipStatus.Active });
            return Task.FromResult(0);
        });
        return (user, slug);
    }

    private async Task RegisterAsync(Guid userId, string slug, SoftwareAuthenticator key, string name = "laptop")
    {
        string token;
        using (var scope = Host().Services.CreateScope())
        {
            var user = await scope.ServiceProvider.GetRequiredService<IDocumentSession>().LoadAsync<User>(userId, Ct);
            var issued = await scope.ServiceProvider.GetRequiredService<ITokenIssuer>().IssueAccessTokenAsync(user!, slug, ct: Ct);
            issued.Allowed.Should().BeTrue();
            token = issued.Token;
        }

        using var client = Client(slug, token);
        using var start = new HttpRequestMessage(HttpMethod.Post, "/api/auth/passkeys/register/start")
        {
            Content = JsonContent.Create(new { currentPassword = Password }),
        };
        var started = await client.SendAsync(start, Ct);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(Ct));
        var options = (await BodyAsync(started)).GetProperty("options");

        var finish = await client.PostAsJsonAsync("/api/auth/passkeys/register/finish",
            new { name, credential = key.Create(options, Origin, RpId, 0) }, Ct);
        finish.StatusCode.Should().Be(HttpStatusCode.Created, await finish.Content.ReadAsStringAsync(Ct));
    }

    private async Task<HttpResponseMessage> SignInAsync(string slug, SoftwareAuthenticator key, uint signCount)
    {
        JsonElement options;
        using (var client = Client(slug))
        {
            var started = await client.PostAsync("/api/auth/passkeys/sign-in/start", null, Ct);
            started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync(Ct));
            options = (await BodyAsync(started)).GetProperty("options");
        }

        using var finishClient = Client(slug);
        return await finishClient.PostAsJsonAsync("/api/auth/passkeys/sign-in/finish",
            new { credential = key.Get(options, Origin, RpId, signCount, true, true) }, Ct);
    }
}
