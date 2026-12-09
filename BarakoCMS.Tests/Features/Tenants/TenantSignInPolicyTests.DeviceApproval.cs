using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using BarakoCMS.ExternalAuth;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OtpNet;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A one-time code carries the purpose and the tenant it was issued for. A device approval code is
/// spent at <c>/api/auth/otp/verify</c> on a tenant whose sign-in list omits <c>otp</c>, only for
/// that purpose, only in the tenant that issued it and only by the account it was issued to.
/// The class is partial so these tests share the helpers in the other part of the file set without
/// adding an integration class, which would move every later class to another collection.
/// </summary>
public partial class TenantSignInPolicyTests
{
    private const string ApprovalCode = "246810";

    /// <summary>Asks for approval until a device is trusted by a code, the way a device-trust module does.</summary>
    private sealed class TrustingGate : IDeviceGate
    {
        public ConcurrentDictionary<Guid, bool> Trusted { get; } = new();

        public Task<IReadOnlyList<System.Security.Claims.Claim>> TrustOnOtpAsync(
            User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct)
        {
            Trusted[user.Id] = true;
            return Task.FromResult<IReadOnlyList<System.Security.Claims.Claim>>([]);
        }

        public Task<DeviceGateResult> EvaluatePasswordAsync(
            User user, barakoCMS.Infrastructure.DeviceContext device, CancellationToken ct) =>
            Task.FromResult(Trusted.ContainsKey(user.Id)
                ? DeviceGateResult.Allowed
                : new DeviceGateResult(DeviceDecision.ApprovalRequired, []));
    }

    private sealed class CapturedMail : IEmailService
    {
        public ConcurrentDictionary<string, string> Codes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default)
        {
            Codes[to] = Regex.Match(body, @">(\d{6})<").Groups[1].Value;
            return Task.CompletedTask;
        }
    }

    private sealed record ApprovalHost(WebApplicationFactory<Program> Factory, TrustingGate Gate, CapturedMail Mail);

    private ApprovalHost NewApprovalHost()
    {
        var gate = new TrustingGate();
        var mail = new CapturedMail();
        var factory = _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<IDeviceGate>();
            s.AddSingleton<IDeviceGate>(gate);
            s.RemoveAll<IEmailService>();
            s.AddSingleton<IEmailService>(mail);
        }));
        return new ApprovalHost(factory, gate, mail);
    }

    private static HttpClient ApprovalClient(ApprovalHost host, string tenant)
    {
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, $"2001:db8:921:{Interlocked.Increment(ref _ip):x}::1");
        client.DefaultRequestHeaders.Add("X-Tenant", tenant);
        return client;
    }

    private async Task<(string Tenant, User User)> PasswordOnlyMemberAsync()
    {
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        return (tenant, await MemberAsync(role.Id, tenant));
    }

    /// <summary>Stores a code the way the service would, returning the challenge an approval code carries.</summary>
    private async Task<string> SeedCodeAsync(
        string email, string? purpose, string? tenant, Guid? userId, DateTime? expiresAt = null,
        int attempts = 0, DateTime? createdAt = null)
    {
        var challenge = purpose == OtpPurposes.DeviceApproval ? barakoCMS.Infrastructure.Auth.OtpChallenge.New() : default;
        await StoreAsync(new OtpCode
        {
            Email = email.ToLowerInvariant(),
            CodeHash = BCrypt.Net.BCrypt.HashPassword(ApprovalCode),
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(10),
            Purpose = purpose,
            TenantSlug = tenant,
            UserId = userId,
            ChallengeHash = challenge.Hash,
            Attempts = attempts,
            CreatedAt = createdAt ?? DateTime.UtcNow,
        });
        return challenge.Challenge;
    }

    private async Task<(string Code, string Challenge)> MailedApprovalCodeAsync(ApprovalHost host, string tenant, User user)
    {
        var login = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = user.Username, password = Password }, Ct);
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync(Ct));
        var body = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("requiresDeviceApproval").GetBoolean().Should().BeTrue("the device is unknown");
        host.Mail.Codes.Should().ContainKey(user.Email);
        var challenge = body.GetProperty("approvalChallenge").GetString();
        challenge.Should().NotBeNullOrEmpty("the login answer hands the caller the challenge that goes with the code");
        return (host.Mail.Codes[user.Email], challenge!);
    }

    private static Task<HttpResponseMessage> VerifyCodeAsync(
        ApprovalHost host, string tenant, string email, string code, string? approvalChallenge = null) =>
        ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/otp/verify", new { email, code, approvalChallenge }, Ct);

    private async Task<OtpCode> LatestCodeAsync(string email)
    {
        using var scope = _fixture.Services.CreateScope();
        var codes = await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<OtpCode>().Where(o => o.Email == email.ToLowerInvariant()).ToListAsync(Ct);
        codes.Should().NotBeEmpty();
        return codes.OrderByDescending(o => o.CreatedAt).First();
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.Clone();

    private async Task<TenantAndUser> OtpTenantMemberAsync()
    {
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        return new TenantAndUser(tenant, await MemberAsync(role.Id, tenant));
    }

    private sealed record TenantAndUser(string Tenant, User User);

    [Fact]
    public async Task A_password_only_tenant_mails_an_approval_code_and_accepts_it_with_its_challenge_and_trusts_the_device()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();

        var (code, challenge) = await MailedApprovalCodeAsync(host, tenant, user);

        var stored = await LatestCodeAsync(user.Email);
        stored.Purpose.Should().Be(OtpPurposes.DeviceApproval);
        stored.TenantSlug.Should().Be(tenant);
        stored.UserId.Should().Be(user.Id);
        stored.ChallengeHash.Should().NotBeNullOrEmpty().And.NotBe(challenge, "only a hash of the challenge is kept");

        var verify = await VerifyCodeAsync(host, tenant, user.Email, code, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().ContainKey(user.Id);
    }

    [Fact]
    public async Task A_password_only_tenant_refuses_an_approval_code_without_its_challenge_and_counts_no_attempt()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        var (code, challenge) = await MailedApprovalCodeAsync(host, tenant, user);

        var none = await VerifyCodeAsync(host, tenant, user.Email, code);
        var wrong = await VerifyCodeAsync(host, tenant, user.Email, code, "not-the-challenge");

        none.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Gate.Trusted.Should().BeEmpty("the mailbox alone does not approve a device");
        var stored = await LatestCodeAsync(user.Email);
        stored.Attempts.Should().Be(0, "a caller without the challenge cannot use up the code's attempts");
        stored.Consumed.Should().BeFalse();

        var right = await VerifyCodeAsync(host, tenant, user.Email, code, challenge);
        right.StatusCode.Should().Be(HttpStatusCode.OK, await right.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_sign_in_code_is_refused_on_a_password_only_tenant()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        await SeedCodeAsync(user.Email, OtpPurposes.SignIn, tenant, user.Id);

        var verify = await VerifyCodeAsync(host, tenant, user.Email, ApprovalCode);

        verify.StatusCode.Should().Be(HttpStatusCode.Forbidden, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().BeEmpty();
    }

    [Fact]
    public async Task An_approval_code_from_one_tenant_is_refused_in_another_and_still_works_where_it_was_issued()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var a = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var b = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var user = await MemberAsync(role.Id, a, b);
        var (code, challenge) = await MailedApprovalCodeAsync(host, a, user);

        var elsewhere = await VerifyCodeAsync(host, b, user.Email, code, challenge);
        elsewhere.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Gate.Trusted.Should().BeEmpty();

        var stored = await LatestCodeAsync(user.Email);
        stored.Attempts.Should().Be(0, "a request from another tenant does not use up the code's attempts");
        stored.Consumed.Should().BeFalse();

        var here = await VerifyCodeAsync(host, a, user.Email, code, challenge);
        here.StatusCode.Should().Be(HttpStatusCode.OK, await here.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_sign_in_code_issued_in_one_tenant_is_refused_in_another_that_also_allows_codes()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var a = await TenantAsync(new TenantSignInPolicy());
        var b = await TenantAsync(new TenantSignInPolicy());
        var user = await MemberAsync(role.Id, a, b);
        await SeedCodeAsync(user.Email, OtpPurposes.SignIn, a, user.Id);

        var elsewhere = await VerifyCodeAsync(host, b, user.Email, ApprovalCode);
        elsewhere.StatusCode.Should().Be(HttpStatusCode.BadRequest, await elsewhere.Content.ReadAsStringAsync(Ct));

        var here = await VerifyCodeAsync(host, a, user.Email, ApprovalCode);
        here.StatusCode.Should().Be(HttpStatusCode.OK, await here.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task An_approval_code_is_refused_for_another_account_and_is_spent()
    {
        var host = NewApprovalHost();
        var (tenant, issuedTo) = await PasswordOnlyMemberAsync();
        var other = await MemberAsync((await RoleAsync()).Id, tenant);
        var challenge = await SeedCodeAsync(other.Email, OtpPurposes.DeviceApproval, tenant, issuedTo.Id);

        var verify = await VerifyCodeAsync(host, tenant, other.Email, ApprovalCode, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.Forbidden, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().BeEmpty();
        (await LatestCodeAsync(other.Email)).Consumed.Should().BeTrue();
    }

    [Fact]
    public async Task A_code_with_no_stored_purpose_or_tenant_is_a_sign_in_code_as_before()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var codesAllowed = await TenantAsync(new TenantSignInPolicy());
        var passwordOnly = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var user = await MemberAsync(role.Id, codesAllowed, passwordOnly);

        await SeedCodeAsync(user.Email, null, null, null);
        var refused = await VerifyCodeAsync(host, passwordOnly, user.Email, ApprovalCode);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "a sign-in code is not spent where the tenant refuses codes");

        var accepted = await VerifyCodeAsync(host, codesAllowed, user.Email, ApprovalCode);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_attempt_cap_and_expiry_still_apply_to_an_approval_code()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        var (code, challenge) = await MailedApprovalCodeAsync(host, tenant, user);

        for (var i = 0; i < 5; i++)
        {
            (await VerifyCodeAsync(host, tenant, user.Email, "000000", challenge)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await LatestCodeAsync(user.Email)).Attempts.Should().BeGreaterThanOrEqualTo(5);
        var capped = await VerifyCodeAsync(host, tenant, user.Email, code, challenge);
        capped.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the right code is refused once the attempts are spent");
        host.Gate.Trusted.Should().BeEmpty();

        var late = await MemberAsync((await RoleAsync()).Id, tenant);
        var lateChallenge = await SeedCodeAsync(late.Email, OtpPurposes.DeviceApproval, tenant, late.Id, DateTime.UtcNow.AddMinutes(-1));
        var expired = await VerifyCodeAsync(host, tenant, late.Email, ApprovalCode, lateChallenge);
        expired.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Gate.Trusted.Should().BeEmpty();
    }

    /// <summary>The problem details body with only the per-request trace id taken out, so every other field is compared.</summary>
    private static async Task<string> WithoutTraceIdAsync(HttpResponseMessage response)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();
        node.Remove("traceId").Should().BeTrue("the body is problem details with a trace id");
        return node.ToJsonString();
    }

    [Fact]
    public async Task Every_refusal_on_a_password_only_tenant_answers_403_with_the_same_body()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        var (_, challenge) = await MailedApprovalCodeAsync(host, tenant, user);
        var unknownEmail = $"nobody{Guid.NewGuid():N}@example.com";

        var unknown = await VerifyCodeAsync(host, tenant, unknownEmail, "000000", challenge);
        var wrong = await VerifyCodeAsync(host, tenant, user.Email, "000000", challenge);
        for (var i = 0; i < 5; i++)
        {
            await VerifyCodeAsync(host, tenant, user.Email, "000000", challenge);
        }
        var capped = await VerifyCodeAsync(host, tenant, user.Email, "000000", challenge);

        unknown.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        capped.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the cap answers as an unknown address does");
        var expected = await WithoutTraceIdAsync(unknown);
        expected.Should().Contain("detail", "the refusal carries its message");
        (await WithoutTraceIdAsync(wrong)).Should().Be(expected);
        (await WithoutTraceIdAsync(capped)).Should().Be(expected);
    }

    [Fact]
    public async Task A_sign_in_code_requested_by_email_records_its_purpose_and_tenant()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await OtpTenantMemberAsync();

        var request = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct);
        request.StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await LatestCodeAsync(user.Email);
        stored.Purpose.Should().Be(OtpPurposes.SignIn);
        stored.TenantSlug.Should().Be(tenant);
        stored.ChallengeHash.Should().BeNull("a sign-in code has no challenge");
    }

    [Fact]
    public async Task A_sign_in_code_requested_in_another_tenant_leaves_a_pending_approval_code_spendable()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var passwordOnly = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var codesAllowed = await TenantAsync(new TenantSignInPolicy());
        var user = await MemberAsync(role.Id, passwordOnly, codesAllowed);
        var (code, challenge) = await MailedApprovalCodeAsync(host, passwordOnly, user);

        var request = await ApprovalClient(host, codesAllowed).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct);
        request.StatusCode.Should().Be(HttpStatusCode.OK);

        var verify = await VerifyCodeAsync(host, passwordOnly, user.Email, code, challenge);
        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().ContainKey(user.Id);
    }

    [Fact]
    public async Task An_approval_code_is_spent_on_a_tenant_that_allows_codes_with_or_without_its_challenge_when_none_is_wrong()
    {
        var host = NewApprovalHost();
        var (tenant, first) = await OtpTenantMemberAsync();
        var second = await MemberAsync((await RoleAsync()).Id, tenant);
        var (firstCode, _) = await MailedApprovalCodeAsync(host, tenant, first);
        var (secondCode, secondChallenge) = await MailedApprovalCodeAsync(host, tenant, second);

        var without = await VerifyCodeAsync(host, tenant, first.Email, firstCode);
        without.StatusCode.Should().Be(HttpStatusCode.OK, "a client that does not send the challenge keeps working here");

        var wrong = await VerifyCodeAsync(host, tenant, second.Email, secondCode, "not-the-challenge");
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a challenge that is sent has to match");
        var right = await VerifyCodeAsync(host, tenant, second.Email, secondCode, secondChallenge);
        right.StatusCode.Should().Be(HttpStatusCode.OK, await right.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_member_with_MFA_gets_the_challenge_and_no_device_is_trusted_before_the_second_factor()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        await StoreAsync(new MfaSecret { Id = user.Id, EncryptedSecret = "x", Enabled = true });
        var challenge = await SeedCodeAsync(user.Email, OtpPurposes.DeviceApproval, tenant, user.Id);

        var verify = await VerifyCodeAsync(host, tenant, user.Email, ApprovalCode, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
        var body = await BodyAsync(verify);
        body.GetProperty("requiresMfa").GetBoolean().Should().BeTrue();
        host.Gate.Trusted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_non_member_with_a_valid_approval_code_is_refused_and_no_device_is_trusted()
    {
        var host = NewApprovalHost();
        var (tenant, _) = await PasswordOnlyMemberAsync();
        var outsider = await MemberAsync((await RoleAsync()).Id);
        var challenge = await SeedCodeAsync(outsider.Email, OtpPurposes.DeviceApproval, tenant, outsider.Id);

        var verify = await VerifyCodeAsync(host, tenant, outsider.Email, ApprovalCode, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.Forbidden, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().BeEmpty();
        (await LatestCodeAsync(outsider.Email)).Consumed.Should().BeTrue();
    }

    [Fact]
    public async Task A_non_member_signing_in_with_the_right_password_is_mailed_no_approval_code()
    {
        var host = NewApprovalHost();
        var (tenant, _) = await PasswordOnlyMemberAsync();
        var outsider = await MemberAsync((await RoleAsync()).Id);

        var login = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = outsider.Username, password = Password }, Ct);

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        host.Mail.Codes.Should().NotContainKey(outsider.Email);
    }

    private async Task<TimeSpan> TimeVerifyAsync(ApprovalHost host, string tenant, string email, string? challenge)
    {
        var watch = Stopwatch.StartNew();
        var response = await VerifyCodeAsync(host, tenant, email, "123456", challenge);
        watch.Stop();
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "a refusal that is not the tenant's own, such as a 429, is not the path being timed");
        return watch.Elapsed;
    }

    private static TimeSpan Median(List<TimeSpan> times)
    {
        times.Should().NotBeEmpty();
        return times.Order().ElementAt(times.Count / 2);
    }

    [Fact]
    public async Task On_a_password_only_tenant_an_address_with_a_pending_approval_code_costs_about_what_an_unknown_one_does()
    {
        var host = NewApprovalHost();
        var (tenant, _) = await PasswordOnlyMemberAsync();
        await TimeVerifyAsync(host, tenant, $"nobody-{Guid.NewGuid():N}@example.com", null);

        var misses = new List<TimeSpan>();
        var checks = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            misses.Add(await TimeVerifyAsync(host, tenant, $"nobody-{Guid.NewGuid():N}@example.com", null));
            var email = $"pending-{Guid.NewGuid():N}@example.com";
            var challenge = await SeedCodeAsync(email, OtpPurposes.DeviceApproval, tenant, Guid.NewGuid());
            checks.Add(await TimeVerifyAsync(host, tenant, email, challenge));
        }

        misses.Should().HaveCount(5);
        checks.Should().HaveCount(5);
        // A real wrong-code check is a hash plus writes and a read, so a miss that runs the hash lands
        // within a small factor of it, in both directions.
        Median(misses).Should().BeGreaterThan(Median(checks) * 0.5, "a miss that skips the hash can be told apart from a real check");
        Median(checks).Should().BeGreaterThan(Median(misses) * 0.5, "a real check is not the quick one");
    }

    private static bool HasChallenge(JsonElement body) =>
        body.TryGetProperty("approvalChallenge", out var value) && value.ValueKind != JsonValueKind.Null;

    private async Task<OtpCode> CodeByIdAsync(Guid id)
    {
        using var scope = _fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IQuerySession>().LoadAsync<OtpCode>(id, Ct))!;
    }

    private async Task<List<OtpCode>> CodesAsync(string email)
    {
        using var scope = _fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<OtpCode>().Where(o => o.Email == email.ToLowerInvariant()).ToListAsync(Ct)).ToList();
    }

    [Fact]
    public async Task A_sign_in_code_requested_in_the_same_tenant_leaves_the_approval_code_spendable_with_its_challenge()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await OtpTenantMemberAsync();
        var (code, challenge) = await MailedApprovalCodeAsync(host, tenant, user);

        var request = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct);
        request.StatusCode.Should().Be(HttpStatusCode.OK);
        var codes = await CodesAsync(user.Email);
        codes.Should().HaveCount(2, "the approval code and the new sign-in code");
        codes.Single(c => c.Purpose == OtpPurposes.DeviceApproval).Consumed.Should().BeFalse("a sign-in request does not replace it");

        var verify = await VerifyCodeAsync(host, tenant, user.Email, code, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
        codes = await CodesAsync(user.Email);
        codes.Single(c => c.Purpose == OtpPurposes.SignIn).Attempts.Should().Be(0, "the sign-in code was not the target");
    }

    [Fact]
    public async Task A_new_sign_in_code_replaces_the_unspent_sign_in_codes_for_the_address_in_every_tenant()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var a = await TenantAsync(new TenantSignInPolicy());
        var b = await TenantAsync(new TenantSignInPolicy());
        var user = await MemberAsync(role.Id, a, b);

        (await ApprovalClient(host, a).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ApprovalClient(host, b).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct)).StatusCode.Should().Be(HttpStatusCode.OK);

        var codes = await CodesAsync(user.Email);
        codes.Should().HaveCount(2);
        codes.Count(c => !c.Consumed).Should().Be(1, "one live sign-in code per address, whatever the tenant");
        codes.Single(c => !c.Consumed).TenantSlug.Should().Be(b);
    }

    [Fact]
    public async Task A_new_approval_code_replaces_only_the_approval_codes_of_its_own_tenant()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var a = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var b = await TenantAsync(new TenantSignInPolicy { Methods = [TenantSignInPolicy.Password] });
        var user = await MemberAsync(role.Id, a, b);
        var (codeA, challengeA) = await MailedApprovalCodeAsync(host, a, user);
        await MailedApprovalCodeAsync(host, b, user);

        var verify = await VerifyCodeAsync(host, a, user.Email, codeA, challengeA);

        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_code_at_its_attempt_cap_stays_the_target_and_does_not_hand_over_an_older_code()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        var user = await MemberAsync(role.Id, tenant);
        await SeedCodeAsync(user.Email, OtpPurposes.SignIn, tenant, user.Id, createdAt: DateTime.UtcNow.AddMinutes(-2));
        await SeedCodeAsync(user.Email, OtpPurposes.SignIn, tenant, user.Id, attempts: 5, createdAt: DateTime.UtcNow.AddMinutes(-1));

        var verify = await VerifyCodeAsync(host, tenant, user.Email, ApprovalCode);

        verify.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the newest code is spent, and the older one is not tried in its place");
        (await CodesAsync(user.Email)).Count(c => !c.Consumed).Should().Be(2);
    }

    [Fact]
    public async Task An_empty_challenge_counts_as_none_and_one_with_spaces_around_it_is_trimmed()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        var (code, challenge) = await MailedApprovalCodeAsync(host, tenant, user);

        (await VerifyCodeAsync(host, tenant, user.Email, code, "")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await VerifyCodeAsync(host, tenant, user.Email, code, "   ")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await LatestCodeAsync(user.Email)).Attempts.Should().Be(0);

        var trimmed = await VerifyCodeAsync(host, tenant, user.Email, code, $"  {challenge} ");
        trimmed.StatusCode.Should().Be(HttpStatusCode.OK, await trimmed.Content.ReadAsStringAsync(Ct));

        var (otpTenant, other) = await OtpTenantMemberAsync();
        var (otherCode, _) = await MailedApprovalCodeAsync(host, otpTenant, other);
        var empty = await VerifyCodeAsync(host, otpTenant, other.Email, otherCode, "");
        empty.StatusCode.Should().Be(HttpStatusCode.OK, "where the tenant allows codes, an empty challenge is no challenge");
    }

    [Fact]
    public async Task The_login_answer_carries_a_challenge_only_when_it_asks_for_device_approval()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();

        var wrong = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = user.Username, password = "not-the-password" }, Ct);
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        HasChallenge(await BodyAsync(wrong)).Should().BeFalse();

        host.Gate.Trusted[user.Id] = true;
        var trusted = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = user.Username, password = Password }, Ct);
        trusted.StatusCode.Should().Be(HttpStatusCode.OK);
        var trustedBody = await BodyAsync(trusted);
        trustedBody.GetProperty("token").GetString().Should().NotBeNullOrEmpty();
        HasChallenge(trustedBody).Should().BeFalse();

        var mfaUser = await MemberAsync((await RoleAsync()).Id, tenant);
        await EnrolMfaAsync(mfaUser);
        var mfa = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = mfaUser.Username, password = Password }, Ct);
        var mfaBody = await BodyAsync(mfa);
        mfaBody.GetProperty("requiresMfa").GetBoolean().Should().BeTrue();
        HasChallenge(mfaBody).Should().BeFalse();
    }

    [Fact]
    public async Task A_non_member_with_MFA_and_a_valid_approval_code_is_refused_before_the_second_factor_is_asked_for()
    {
        var host = NewApprovalHost();
        var (tenant, _) = await PasswordOnlyMemberAsync();
        var outsider = await MemberAsync((await RoleAsync()).Id);
        await StoreAsync(new MfaSecret { Id = outsider.Id, EncryptedSecret = "x", Enabled = true });
        var challenge = await SeedCodeAsync(outsider.Email, OtpPurposes.DeviceApproval, tenant, outsider.Id);

        var verify = await VerifyCodeAsync(host, tenant, outsider.Email, ApprovalCode, challenge);

        verify.StatusCode.Should().Be(HttpStatusCode.Forbidden, "an MFA challenge is not minted for an account the tenant refuses");
        host.Gate.Trusted.Should().BeEmpty();
    }

    private async Task<IReadOnlyList<string>> EnrolMfaAsync(User user)
    {
        using var scope = _fixture.Services.CreateScope();
        var mfa = scope.ServiceProvider.GetRequiredService<barakoCMS.Infrastructure.Auth.Mfa.IMfaService>();
        var (secret, _) = await mfa.BeginSetupAsync(user, Ct);
        var recovery = await mfa.ConfirmSetupAsync(user.Id, new Totp(Base32Encoding.ToBytes(secret)).ComputeTotp(), Ct);
        recovery.Should().NotBeNull();
        return recovery!;
    }

    private async Task<(HttpStatusCode Status, bool Trusted)> MfaSignInAsync(ApprovalHost host, string tenant, User user)
    {
        var recovery = await EnrolMfaAsync(user);
        var login = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = user.Username, password = Password }, Ct);
        var challenge = (await BodyAsync(login)).GetProperty("mfaChallengeToken").GetString();
        var verify = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/mfa/verify",
            new { challengeToken = challenge, code = recovery[0] }, Ct);
        return (verify.StatusCode, host.Gate.Trusted.ContainsKey(user.Id));
    }

    [Fact]
    public async Task Completing_MFA_trusts_the_device_of_a_member_and_not_of_a_non_member()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        var member = await MemberAsync(role.Id, tenant);
        var outsider = await MemberAsync(role.Id);

        var control = await MfaSignInAsync(host, tenant, member);
        control.Status.Should().Be(HttpStatusCode.OK);
        control.Trusted.Should().BeTrue("the control: a member's device is trusted once the second factor passes");

        var refused = await MfaSignInAsync(host, tenant, outsider);
        refused.Status.Should().Be(HttpStatusCode.BadRequest);
        refused.Trusted.Should().BeFalse();
    }

    [Fact]
    public async Task Confirming_a_sign_in_link_trusts_the_device_of_a_member_and_not_of_a_non_member()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        var member = await MemberAsync(role.Id, tenant);
        var outsider = await MemberAsync(role.Id);

        async Task<HttpStatusCode> ConfirmAsync(User user)
        {
            var row = new MagicLinkToken
            {
                Email = user.Email.ToLowerInvariant(),
                TenantSlug = tenant,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            };
            var (token, hash) = barakoCMS.Infrastructure.Auth.EmailVerificationToken.Create(row.Id);
            row.TokenHash = hash;
            await StoreAsync(row);
            return (await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/magic-link/confirm", new { token }, Ct)).StatusCode;
        }

        (await ConfirmAsync(member)).Should().Be(HttpStatusCode.OK);
        host.Gate.Trusted.Should().ContainKey(member.Id, "the control: a member's device is trusted");

        (await ConfirmAsync(outsider)).Should().Be(HttpStatusCode.BadRequest);
        host.Gate.Trusted.Should().NotContainKey(outsider.Id);
    }

    [Fact]
    public async Task A_social_sign_in_trusts_the_device_of_a_member_and_not_of_a_non_member()
    {
        var gate = new TrustingGate();
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        var member = await MemberAsync(role.Id, tenant);
        var outsider = await MemberAsync(role.Id);

        async Task<bool> AllowedAsync(User user)
        {
            using var scope = _fixture.Services.CreateScope();
            var provider = scope.ServiceProvider;
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Headers["User-Agent"] = "device-approval-tests";
            var (social, _) = await SocialSignIn.IssueForProviderAsync(
                provider.GetRequiredService<IDocumentSession>(),
                provider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                gate,
                provider.GetRequiredService<barakoCMS.Infrastructure.Auth.ITokenIssuer>(),
                provider.GetRequiredService<barakoCMS.Infrastructure.Auth.Mfa.IMfaService>(),
                context, ExternalProviders.Google, "sub-" + Guid.NewGuid().ToString("N"),
                user.Email, emailVerified: true, tenant, Ct);
            return social.Allowed;
        }

        (await AllowedAsync(member)).Should().BeTrue("the control: a member signs in");
        gate.Trusted.Should().ContainKey(member.Id);

        (await AllowedAsync(outsider)).Should().BeFalse();
        gate.Trusted.Should().NotContainKey(outsider.Id);
    }

    [Fact]
    public async Task A_code_at_its_attempt_cap_costs_about_what_an_unknown_address_does_on_a_password_only_tenant()
    {
        var host = NewApprovalHost();
        var (tenant, _) = await PasswordOnlyMemberAsync();
        await TimeVerifyAsync(host, tenant, $"nobody-{Guid.NewGuid():N}@example.com", null);

        var misses = new List<TimeSpan>();
        var capped = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            misses.Add(await TimeVerifyAsync(host, tenant, $"nobody-{Guid.NewGuid():N}@example.com", null));
            var email = $"capped-{Guid.NewGuid():N}@example.com";
            var challenge = await SeedCodeAsync(email, OtpPurposes.DeviceApproval, tenant, Guid.NewGuid(), attempts: 5);
            capped.Add(await TimeVerifyAsync(host, tenant, email, challenge));
        }

        misses.Should().HaveCount(5);
        capped.Should().HaveCount(5);
        // Both pay for one hash. A capped code that skipped it answers in a fraction of a hash.
        Median(capped).Should().BeGreaterThan(Median(misses) * 0.5, "a capped code that skips the hash can be told apart from a miss");
        Median(misses).Should().BeGreaterThan(Median(capped) * 0.5);
    }
}
