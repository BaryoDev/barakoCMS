using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BarakoCMS.ExternalAuth;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A tenant's sign-up policy decides who joins it through registration, social sign-in and
/// invitations, and a tenant with no policy, like the default tenant, behaves as before (#914). Its
/// submission policy names the rate limit its registrations are held to and what they are counted by,
/// and a tenant that sets none keeps the registration limit (#925).
/// </summary>
[Collection("Integration2")]
public class TenantSignUpPolicyTests
{
    private const string Password = "ValidPassword123!";
    private static int _ip;

    private readonly IntegrationTestFixture _fixture;

    public TenantSignUpPolicyTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NextIp() => $"2001:db8:914:{Interlocked.Increment(ref _ip):x}::1";

    private HttpClient Client(string? tenant)
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        if (tenant is not null)
        {
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        }
        return client;
    }

    private async Task<Role> MemberRoleAsync(string? tenant = null)
    {
        var role = new Role { Id = Guid.NewGuid(), Name = $"member-{Guid.NewGuid():N}"[..20], Description = "sign-up role", TenantSlug = tenant };
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(role);
        await session.SaveChangesAsync(Ct);
        return role;
    }

    private async Task<string> TenantAsync(TenantSignUp signUp, Guid? roleId = null, TenantStatus status = TenantStatus.Active)
    {
        var slug = $"su-{Guid.NewGuid():N}"[..16];
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, SignUp = signUp, SignUpRoleId = roleId, Status = status });
        await session.SaveChangesAsync(Ct);
        _fixture.Services.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.ITenantDomainSource>().Invalidate();
        return slug;
    }

    private static (string Username, string Email) Identity()
    {
        var id = $"su{Guid.NewGuid():N}"[..20];
        return (id, $"{id}@example.com");
    }

    private Task<HttpResponseMessage> RegisterAsync(string? tenant, string username, string email) =>
        Client(tenant).PostAsJsonAsync("/api/auth/register", new { username, email, password = Password }, Ct);

    private async Task<PendingRegistration?> PendingAsync(string email)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Query<PendingRegistration>().FirstOrDefaultAsync(p => p.Email == email && !p.Consumed, Ct);
    }

    /// <summary>A pending registration as the register endpoint stores it, with a token this test knows.</summary>
    private async Task<string> SeedPendingAsync(string username, string email, string? tenantSlug)
    {
        var pending = new PendingRegistration
        {
            Username = username,
            Email = email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password),
            ExpiresAt = DateTime.UtcNow.AddHours(1),
            TenantSlug = tenantSlug,
        };
        var (token, hash) = EmailVerificationToken.Create(pending.Id);
        pending.TokenHash = hash;

        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(pending);
        await session.SaveChangesAsync(Ct);
        return token;
    }

    private async Task<User?> UserAsync(string email)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Query<User>().FirstOrDefaultAsync(u => u.NormalizedEmail == email, Ct);
    }

    private async Task<IReadOnlyList<Membership>> MembershipsAsync(Guid userId, string slug)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Query<Membership>().Where(m => m.UserId == userId && m.TenantSlug == slug).ToListAsync(Ct);
    }

    private Task<HttpResponseMessage> LoginAsync(string tenant, string username) =>
        Client(tenant).PostAsJsonAsync("/api/auth/login", new { username, password = Password }, Ct);

    [Fact]
    public async Task A_person_who_registers_on_an_open_tenant_becomes_a_member_with_its_role_and_can_sign_in()
    {
        var role = await MemberRoleAsync();
        var slug = await TenantAsync(TenantSignUp.Open, role.Id);
        var (username, email) = Identity();

        var registered = await RegisterAsync(slug, username, email);
        registered.StatusCode.Should().Be(HttpStatusCode.OK, await registered.Content.ReadAsStringAsync(Ct));
        (await PendingAsync(email))!.TenantSlug.Should().Be(slug, "verification has to know which tenant the registration joins");

        var token = await SeedPendingAsync(username, email, slug);
        var verified = await Client(null).PostAsJsonAsync("/api/auth/register/verify", new { token, password = Password }, Ct);
        verified.StatusCode.Should().Be(HttpStatusCode.OK, await verified.Content.ReadAsStringAsync(Ct));

        var user = await UserAsync(email);
        user.Should().NotBeNull();
        user!.RoleIds.Should().BeEmpty("the tenant's role is what an open sign-up holds, not a global one");

        var memberships = await MembershipsAsync(user.Id, slug);
        memberships.Should().HaveCount(1);
        memberships[0].Status.Should().Be(MembershipStatus.Active);
        memberships[0].RoleIds.Should().Equal(role.Id);

        var login = await LoginAsync(slug, username);
        login.StatusCode.Should().Be(HttpStatusCode.OK, "the membership is what the issuer looks for: " + await login.Content.ReadAsStringAsync(Ct));
        var body = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("token").GetString().Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(TenantSignUp.InviteOnly)]
    [InlineData(TenantSignUp.Closed)]
    public async Task Registration_is_refused_by_a_tenant_that_takes_no_sign_ups(TenantSignUp policy)
    {
        var slug = await TenantAsync(policy);
        var (username, email) = Identity();

        var refused = await RegisterAsync(slug, username, email);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PendingAsync(email)).Should().BeNull("nothing is recorded for a sign-up the tenant does not take");
    }

    [Fact]
    public async Task Registration_is_refused_by_a_suspended_open_tenant()
    {
        var role = await MemberRoleAsync();
        var slug = await TenantAsync(TenantSignUp.Open, role.Id, TenantStatus.Suspended);
        var (username, email) = Identity();

        (await RegisterAsync(slug, username, email)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_verification_after_the_tenant_stopped_taking_sign_ups_creates_nothing()
    {
        var slug = await TenantAsync(TenantSignUp.InviteOnly);
        var (username, email) = Identity();
        var token = await SeedPendingAsync(username, email, slug);

        var verified = await Client(null).PostAsJsonAsync("/api/auth/register/verify", new { token, password = Password }, Ct);

        verified.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await UserAsync(email)).Should().BeNull();
    }

    [Fact]
    public async Task The_default_tenant_and_a_tenant_with_no_policy_register_as_before()
    {
        var notSet = await TenantAsync(TenantSignUp.NotSet);

        foreach (var tenant in new string?[] { null, notSet })
        {
            var (username, email) = Identity();
            var registered = await RegisterAsync(tenant, username, email);
            registered.StatusCode.Should().Be(HttpStatusCode.OK, await registered.Content.ReadAsStringAsync(Ct));

            var pending = await PendingAsync(email);
            pending.Should().NotBeNull();
            pending!.TenantSlug.Should().BeNull("no policy joins the registration to a tenant");

            var token = await SeedPendingAsync(username, email, null);
            (await Client(null).PostAsJsonAsync("/api/auth/register/verify", new { token, password = Password }, Ct))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            var user = await UserAsync(email);
            user!.RoleIds.Should().Equal([barakoCMS.Data.DataSeeder.UserRoleId], "the global User role, as registration always gave");
        }
    }

    private async Task<SocialSignIn.Tokens> SocialAsync(string email, string club)
    {
        // Called outside a request, so token creation reads FastEndpoints' static resolver, which a
        // class that disposed its own host can leave pointing at a disposed provider.
        FastEndpointsResolver.RepairIfDisposed([_fixture.Services]);

        using var scope = _fixture.Services.CreateScope();
        var provider = scope.ServiceProvider;
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Headers["User-Agent"] = "sign-up-policy-tests";

        var (tokens, _) = await SocialSignIn.IssueForProviderAsync(
            provider.GetRequiredService<IDocumentSession>(),
            provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            provider.GetRequiredService<barakoCMS.Core.Interfaces.IDeviceGate>(),
            provider.GetRequiredService<ITokenIssuer>(),
            provider.GetRequiredService<barakoCMS.Infrastructure.Auth.Mfa.IMfaService>(),
            context, BarakoCMS.ExternalAuth.ExternalProviders.Google, "sub-" + Guid.NewGuid().ToString("N"),
            email, emailVerified: true, club, Ct);
        return tokens;
    }

    [Fact]
    public async Task Social_sign_in_on_an_open_tenant_creates_a_member_and_signs_them_in()
    {
        var role = await MemberRoleAsync();
        var slug = await TenantAsync(TenantSignUp.Open, role.Id);
        var email = $"social-{Guid.NewGuid():N}@example.com";

        var tokens = await SocialAsync(email, slug);

        tokens.Allowed.Should().BeTrue();
        var user = await UserAsync(email);
        var memberships = await MembershipsAsync(user!.Id, slug);
        memberships.Should().HaveCount(1);
        memberships[0].RoleIds.Should().Equal(role.Id);
    }

    [Fact]
    public async Task Social_sign_in_on_an_invite_only_tenant_creates_no_account()
    {
        var slug = await TenantAsync(TenantSignUp.InviteOnly);
        var email = $"social-{Guid.NewGuid():N}@example.com";

        var tokens = await SocialAsync(email, slug);

        tokens.Allowed.Should().BeFalse();
        (await UserAsync(email)).Should().BeNull("a refused sign-up leaves no account behind");
    }

    [Fact]
    public async Task Open_sign_up_does_not_bring_back_a_member_an_administrator_removed()
    {
        var role = await MemberRoleAsync();
        var slug = await TenantAsync(TenantSignUp.Open, role.Id);
        var email = $"social-{Guid.NewGuid():N}@example.com";
        (await SocialAsync(email, slug)).Allowed.Should().BeTrue("the control: the first sign-up joins");

        var user = await UserAsync(email);
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            var membership = (await MembershipsAsync(user!.Id, slug)).Single();
            membership.Status = MembershipStatus.Removed;
            session.Store(membership);
            await session.SaveChangesAsync(Ct);
        }

        var again = await SocialAsync(email, slug);

        again.Allowed.Should().BeFalse("signing up again is not a way back in");
        var memberships = await MembershipsAsync(user!.Id, slug);
        memberships.Should().HaveCount(1);
        memberships[0].Status.Should().Be(MembershipStatus.Removed);
    }

    [Fact]
    public async Task Social_sign_in_does_not_make_an_existing_account_a_member_of_an_open_tenant()
    {
        var role = await MemberRoleAsync();
        var slug = await TenantAsync(TenantSignUp.Open, role.Id);
        var (username, email) = Identity();
        var existing = new User { Id = Guid.NewGuid(), Username = username, Email = email, PasswordHash = "" };
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(existing);
            await session.SaveChangesAsync(Ct);
        }

        var tokens = await SocialAsync(email, slug);

        tokens.Allowed.Should().BeFalse("an existing account signs in, and it is not a member here");
        (await MembershipsAsync(existing.Id, slug)).Should().BeEmpty();
    }

    private async Task<HttpResponseMessage> InviteAsync(string slug, string email)
    {
        var admin = await TenantProfileSeed.AdminInAsync(_fixture, slug, Ct);
        return await admin.PostAsJsonAsync("/api/tenants/members", new { email, roleIds = Array.Empty<Guid>() }, Ct);
    }

    [Fact]
    public async Task An_invitation_works_on_an_invite_only_tenant()
    {
        var slug = await TenantAsync(TenantSignUp.InviteOnly);

        var invited = await InviteAsync(slug, $"invitee-{Guid.NewGuid():N}@example.com");

        invited.StatusCode.Should().Be(HttpStatusCode.OK, await invited.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_closed_tenant_refuses_an_invitation_that_would_create_an_account_and_adds_an_existing_one()
    {
        var slug = await TenantAsync(TenantSignUp.Closed);
        var newcomer = $"invitee-{Guid.NewGuid():N}@example.com";

        var refused = await InviteAsync(slug, newcomer);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await UserAsync(newcomer)).Should().BeNull();

        var existing = $"existing-{Guid.NewGuid():N}@example.com";
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(new User { Id = Guid.NewGuid(), Username = existing, Email = existing, PasswordHash = string.Empty });
            await session.SaveChangesAsync(Ct);
        }

        (await InviteAsync(slug, existing)).StatusCode.Should().Be(HttpStatusCode.OK, "an account that exists is not a sign-up");
    }

    private async Task<HttpResponseMessage> SetPolicyAsync(string slug, object body)
    {
        var admin = _fixture.CreateClient();
        admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", await _fixture.StoredUserTokenAsync("SuperAdmin"));
        return await admin.PutAsJsonAsync($"/api/tenants/{slug}", body, Ct);
    }

    [Fact]
    public async Task The_policy_is_set_through_the_tenant_api_and_refuses_a_role_that_reaches_past_the_tenant()
    {
        var slug = await TenantAsync(TenantSignUp.NotSet);
        var role = await MemberRoleAsync(slug);

        var set = await SetPolicyAsync(slug, new { name = slug, signUp = "Open", signUpRoleId = role.Id });
        set.StatusCode.Should().Be(HttpStatusCode.OK, await set.Content.ReadAsStringAsync(Ct));
        var body = await set.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("signUp").GetString().Should().Be("Open");
        body.GetProperty("signUpRoleId").GetGuid().Should().Be(role.Id);

        (await SetPolicyAsync(slug, new { name = slug, signUp = "Open" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "Open needs a role");
        (await SetPolicyAsync(slug, new { name = slug, signUp = "Open", signUpRoleId = SystemRoles.SuperAdminRoleId }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "whoever signs up must not become a SuperAdmin");

        var platform = new Role
        {
            Id = Guid.NewGuid(), Name = $"plat-{Guid.NewGuid():N}"[..18],
            SystemCapabilities = [SystemCapabilities.ManageTenants],
        };
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(platform);
            await session.SaveChangesAsync(Ct);
        }

        (await SetPolicyAsync(slug, new { name = slug, signUp = "Open", signUpRoleId = platform.Id }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "nor holder of a platform capability");
        (await SetPolicyAsync(slug, new { name = slug, signUp = "Closed", signUpRoleId = role.Id }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "a role is only read with Open");

        var elsewhere = await MemberRoleAsync(await TenantAsync(TenantSignUp.NotSet));
        (await SetPolicyAsync(slug, new { name = slug, signUp = "Open", signUpRoleId = elsewhere.Id }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "another tenant's role is not this tenant's to give");

        var untouched = await SetPolicyAsync(slug, new { name = slug });
        (await untouched.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("signUp").GetString().Should().Be("Open",
            "an update that leaves signUp out keeps the policy");
    }

    // The submission policy (#925): registration counted by the rate limit a tenant names. It needs
    // rate limit policies and a renderer key, so it runs on a host of its own that shares the database.
    private const string RendererKey = "renderer-key-for-submission-0123456789abc"; // allow-secret
    private static readonly Lock SubmissionGate = new();
    private static WebApplicationFactory<Program>? _submissionHost;
    private static int _visitor;

    private WebApplicationFactory<Program> SubmissionHost
    {
        get
        {
            lock (SubmissionGate)
            {
                return _submissionHost ??= _fixture.WithSettings(new Dictionary<string, string?>
                {
                    ["RateLimiting:Registration:PermitLimit"] = "2",
                    ["RateLimiting:Renderer:Key"] = RendererKey,
                    ["RateLimiting:Policies:tight:PermitLimit"] = "1",
                    ["RateLimiting:Policies:tight:WindowSeconds"] = "3600",
                    ["RateLimiting:Policies:roomy:PermitLimit"] = "50",
                    ["RateLimiting:Policies:roomy:WindowSeconds"] = "3600",
                    ["RateLimiting:Policies:per-visitor:PermitLimit"] = "2",
                    ["RateLimiting:Policies:per-visitor:WindowSeconds"] = "3600",
                    ["RateLimiting:Policies:by-user:PermitLimit"] = "5",
                    ["RateLimiting:Policies:by-user:Partition"] = "User",
                });
            }
        }
    }

    private static string NextVisitor() => $"198.51.100.{Interlocked.Increment(ref _visitor) % 250 + 1}";

    private HttpClient SubmissionClient(string? tenant, string? ip = null, string? key = null, string? visitor = null, string? host = null)
    {
        var client = SubmissionHost.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, ip ?? NextIp());
        if (tenant is not null)
            client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        if (key is not null)
            client.DefaultRequestHeaders.Add("X-Barako-Renderer-Key", key);
        if (visitor is not null)
            client.DefaultRequestHeaders.Add("X-Barako-Visitor-IP", visitor);
        if (host is not null)
            client.DefaultRequestHeaders.Host = host;
        return client;
    }

    private async Task<HttpClient> SubmissionAdminAsync()
    {
        var signedIn = await _fixture.CreateClientAsync("SuperAdmin");
        var client = SubmissionHost.CreateClient();
        client.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    private async Task<string> SubmissionTenantAsync(
        string? rateLimit = null, TenantSubmissionPartition partition = TenantSubmissionPartition.Address,
        TenantSignUp? signUp = null, Guid? signUpRoleId = null)
    {
        // A policy applies only to a tenant a registration joins, so one that names a limit is Open unless told otherwise.
        var mode = signUp ?? (rateLimit is null ? TenantSignUp.NotSet : TenantSignUp.Open);
        var role = mode == TenantSignUp.Open ? signUpRoleId ?? Guid.NewGuid() : (Guid?)null;
        var slug = $"sp-{Guid.NewGuid():N}"[..16];
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        session.Store(new Tenant
        {
            Id = Guid.NewGuid(), Slug = slug, Name = slug, SignUp = mode, SignUpRoleId = role,
            Submission = new TenantSubmissionPolicy { RateLimit = rateLimit, Partition = partition },
        });
        await session.SaveChangesAsync(Ct);
        _fixture.Services.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.ITenantDomainSource>().Invalidate();
        SubmissionHost.Services.GetRequiredService<barakoCMS.Infrastructure.Multitenancy.ITenantDomainSource>().Invalidate();
        return slug;
    }

    private async Task<Tenant> StoredTenantAsync(string slug)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IQuerySession>();
        return await session.Query<Tenant>().SingleAsync(t => t.Slug == slug, Ct);
    }

    private static Task<HttpResponseMessage> RegisterOnceAsync(HttpClient client)
    {
        var id = $"sp{Guid.NewGuid():N}"[..20];
        return client.PostAsJsonAsync("/api/auth/register", new { username = id, email = $"{id}@example.com", password = Password }, Ct);
    }

    private static async Task<List<HttpStatusCode>> RegistrationsAsync(int count, Func<HttpClient> client)
    {
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < count; i++)
        {
            using var response = await RegisterOnceAsync(client());
            codes.Add(response.StatusCode);
        }
        return codes;
    }

    private const HttpStatusCode Ok = HttpStatusCode.OK;
    private const HttpStatusCode Refused = HttpStatusCode.TooManyRequests;

    [Fact]
    public async Task Saving_a_policy_that_names_an_unknown_limit_answers_400_and_stores_nothing()
    {
        var slug = await SubmissionTenantAsync();
        var admin = await SubmissionAdminAsync();

        var response = await admin.PutAsJsonAsync($"/api/tenants/{slug}",
            new { name = slug, submission = new { rateLimit = "no-such-limit" } }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
        (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("rateLimit");
        (await StoredTenantAsync(slug)).Submission.RateLimit.Should().BeNull();

        var created = await admin.PostAsJsonAsync("/api/tenants",
            new { handle = $"sp-{Guid.NewGuid():N}"[..16], name = "New", submission = new { rateLimit = "no-such-limit" } }, Ct);
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a new tenant is held to the same rule");
    }

    [Fact]
    public async Task Saving_a_policy_that_counts_by_user_answers_400_since_a_sign_up_has_no_user()
    {
        var slug = await SubmissionTenantAsync();
        var admin = await SubmissionAdminAsync();

        var response = await admin.PutAsJsonAsync($"/api/tenants/{slug}",
            new { name = slug, submission = new { rateLimit = "by-user" } }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_known_policy_is_stored_and_returned_left_alone_when_left_out_and_cleared_with_null()
    {
        var slug = await SubmissionTenantAsync();
        var admin = await SubmissionAdminAsync();

        var saved = await admin.PutAsJsonAsync($"/api/tenants/{slug}",
            new { name = slug, submission = new { rateLimit = "tight", partition = "Tenant" } }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var body = await saved.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("submission").GetProperty("rateLimit").GetString().Should().Be("tight");
        body.GetProperty("submission").GetProperty("partition").GetString().Should().Be("Tenant");
        (await StoredTenantAsync(slug)).Submission.Should().BeEquivalentTo(
            new TenantSubmissionPolicy { RateLimit = "tight", Partition = TenantSubmissionPartition.Tenant });

        (await admin.PutAsJsonAsync($"/api/tenants/{slug}", new { name = "Renamed" }, Ct)).StatusCode.Should().Be(Ok);
        (await StoredTenantAsync(slug)).Submission.RateLimit.Should().Be("tight", "a save that leaves it out leaves it as it is");

        (await admin.PutAsJsonAsync($"/api/tenants/{slug}", new { name = slug, submission = new { rateLimit = (string?)null } }, Ct))
            .StatusCode.Should().Be(Ok);
        (await StoredTenantAsync(slug)).Submission.RateLimit.Should().BeNull();
    }

    [Fact]
    public async Task A_policy_saved_through_the_API_limits_that_tenant_while_another_keeps_the_default()
    {
        var strict = await SubmissionTenantAsync(signUp: TenantSignUp.Open);
        var plain = await SubmissionTenantAsync();
        var admin = await SubmissionAdminAsync();
        (await admin.PutAsJsonAsync($"/api/tenants/{strict}", new { name = strict, submission = new { rateLimit = "tight" } }, Ct))
            .StatusCode.Should().Be(Ok);
        var ip = NextIp();

        (await RegistrationsAsync(2, () => SubmissionClient(strict, ip))).Should().BeEquivalentTo(new[] { Ok, Refused }, o => o.WithStrictOrdering(), "the saved policy allows one an hour");
        (await RegistrationsAsync(3, () => SubmissionClient(plain, ip))).Should().BeEquivalentTo(new[] { Ok, Ok, Refused }, o => o.WithStrictOrdering(), "the other tenant keeps the default of two");
    }

    [Fact]
    public async Task With_no_policy_registration_keeps_the_old_limit_per_address()
    {
        var plain = await SubmissionTenantAsync();
        var ip = NextIp();

        (await RegistrationsAsync(3, () => SubmissionClient(plain, ip))).Should().Equal(Ok, Ok, Refused);
        var defaultIp = NextIp();
        (await RegistrationsAsync(3, () => SubmissionClient(null, defaultIp))).Should().BeEquivalentTo(new[] { Ok, Ok, Refused }, o => o.WithStrictOrdering(), "the default tenant has no policy and counts the same way");
        (await RegistrationsAsync(1, () => SubmissionClient(plain, NextIp()))).Should().BeEquivalentTo(new[] { Ok }, o => o.WithStrictOrdering(), "another address has its own bucket");
    }

    [Fact]
    public async Task Two_visitors_posting_through_one_renderer_with_the_key_are_limited_separately()
    {
        var slug = await SubmissionTenantAsync("per-visitor");
        var renderer = NextIp();
        var first = NextVisitor();
        var second = NextVisitor();

        (await RegistrationsAsync(3, () => SubmissionClient(slug, renderer, RendererKey, first))).Should().Equal(Ok, Ok, Refused);
        (await RegistrationsAsync(2, () => SubmissionClient(slug, renderer, RendererKey, second)))
            .Should().BeEquivalentTo(new[] { Ok, Ok }, o => o.WithStrictOrdering(), "the second visitor is counted on its own address and not on the renderer's");
    }

    [Fact]
    public async Task The_same_visitors_without_the_key_share_the_socket_bucket()
    {
        var slug = await SubmissionTenantAsync("per-visitor");
        var socket = NextIp();

        (await RegistrationsAsync(1, () => SubmissionClient(slug, socket, visitor: NextVisitor()))).Should().Equal(Ok);
        (await RegistrationsAsync(1, () => SubmissionClient(slug, socket, visitor: NextVisitor()))).Should().Equal(Ok);
        (await RegistrationsAsync(1, () => SubmissionClient(slug, socket, visitor: NextVisitor())))
            .Should().BeEquivalentTo(new[] { Refused }, o => o.WithStrictOrdering(), "without the key the header is only a header, and the socket address is the visitor");
    }

    [Fact]
    public async Task A_policy_that_was_removed_from_configuration_falls_back_to_the_default_and_answers_no_error()
    {
        var slug = await SubmissionTenantAsync("removed-from-config");
        var ip = NextIp();

        (await RegistrationsAsync(3, () => SubmissionClient(slug, ip))).Should().Equal(Ok, Ok, Refused);
    }

    [Fact]
    public async Task The_limit_that_counts_is_the_one_of_the_tenant_the_registration_lands_in()
    {
        var role = new Role { Id = Guid.NewGuid(), Name = $"member-{Guid.NewGuid():N}"[..20], Description = "sign-up role" };
        using (var scope = _fixture.Services.CreateScope())
        {
            var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
            session.Store(role);
            await session.SaveChangesAsync(Ct);
        }

        var strict = await SubmissionTenantAsync("tight", signUp: TenantSignUp.Open, signUpRoleId: role.Id);
        var roomy = await SubmissionTenantAsync("roomy");
        var ip = NextIp();

        // The header names the tenant that is written to. The host names another, whose policy allows more.
        var codes = await RegistrationsAsync(2, () => SubmissionClient(strict, ip, host: $"{roomy}.barako.test"));
        codes.Should().BeEquivalentTo(new[] { Ok, Refused }, o => o.WithStrictOrdering(), "the policy counted is the strict tenant's, which is where the account would join");

        using var read = _fixture.Services.CreateScope();
        var pending = await read.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<PendingRegistration>().Where(p => p.TenantSlug == strict).ToListAsync(Ct);
        pending.Should().HaveCount(1);

        (await RegistrationsAsync(4, () => SubmissionClient(null, ip, host: $"{roomy}.barako.test")))
            .Should().HaveCount(4).And.OnlyContain(c => c == Ok, "with no header the host names the tenant, so its own policy counts");
    }

    [Fact]
    public async Task A_tenant_with_a_policy_but_no_open_sign_up_is_counted_by_the_default_limit()
    {
        // A caller can name any Active tenant in X-Tenant. An account made under this one joins nothing,
        // so the tenant's roomy policy must not be what limits it.
        var lax = await SubmissionTenantAsync("roomy", signUp: TenantSignUp.NotSet);
        var ip = NextIp();

        (await RegistrationsAsync(3, () => SubmissionClient(lax, ip))).Should()
            .BeEquivalentTo(new[] { Ok, Ok, Refused }, o => o.WithStrictOrdering(), "the default of two applies, not the policy's fifty");
    }

    [Fact]
    public async Task Changing_the_policy_writes_one_audit_entry_to_the_tenants_log_and_saving_it_again_writes_none()
    {
        var slug = await SubmissionTenantAsync();
        var admin = await SubmissionAdminAsync();
        var body = new { name = slug, submission = new { rateLimit = "tight", partition = "Tenant" } };

        (await admin.PutAsJsonAsync($"/api/tenants/{slug}", body, Ct)).StatusCode.Should().Be(Ok);
        (await admin.PutAsJsonAsync($"/api/tenants/{slug}", body, Ct)).StatusCode.Should().Be(Ok);

        using var scope = _fixture.Services.CreateScope();
        var entries = await scope.ServiceProvider.GetRequiredService<IQuerySession>().Query<AuditEvent>()
            .Where(e => e.Action == "tenant.submission_changed" && e.TenantSlug == slug).ToListAsync(Ct);
        entries.Should().HaveCount(1);
        entries[0].Metadata.Should().NotBeNull();
        entries[0].Metadata!["rateLimit"].ToString().Should().Be("tight");
        entries[0].Metadata!["partition"].ToString().Should().Be("Tenant");
        entries[0].TargetId.Should().Be(slug);
    }
}
