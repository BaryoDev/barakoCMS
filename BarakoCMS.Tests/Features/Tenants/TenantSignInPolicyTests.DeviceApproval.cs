using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A one-time code carries the purpose and the tenant it was issued for. A device approval code is
/// spent at <c>/api/auth/otp/verify</c> on a tenant whose sign-in list omits <c>otp</c>, only for
/// that purpose, only in the tenant that issued it and only by the account it was issued to.
/// The class is partial so these tests share the helpers above without adding an integration class,
/// which would move every later class to another collection.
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

    private async Task SeedCodeAsync(string email, string? purpose, string? tenant, Guid? userId, DateTime? expiresAt = null) =>
        await StoreAsync(new OtpCode
        {
            Email = email.ToLowerInvariant(),
            CodeHash = BCrypt.Net.BCrypt.HashPassword(ApprovalCode),
            ExpiresAt = expiresAt ?? DateTime.UtcNow.AddMinutes(10),
            Purpose = purpose,
            TenantSlug = tenant,
            UserId = userId,
        });

    private async Task<string> MailedApprovalCodeAsync(ApprovalHost host, string tenant, User user)
    {
        var login = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/login",
            new { username = user.Username, password = Password }, Ct);
        login.StatusCode.Should().Be(HttpStatusCode.OK, await login.Content.ReadAsStringAsync(Ct));
        var body = await login.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("requiresDeviceApproval").GetBoolean().Should().BeTrue("the device is unknown");
        host.Mail.Codes.Should().ContainKey(user.Email);
        return host.Mail.Codes[user.Email];
    }

    private static Task<HttpResponseMessage> VerifyCodeAsync(ApprovalHost host, string tenant, string email, string code) =>
        ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/otp/verify", new { email, code }, Ct);

    private async Task<OtpCode> LatestCodeAsync(string email)
    {
        using var scope = _fixture.Services.CreateScope();
        var codes = await scope.ServiceProvider.GetRequiredService<IQuerySession>()
            .Query<OtpCode>().Where(o => o.Email == email.ToLowerInvariant()).ToListAsync(Ct);
        codes.Should().NotBeEmpty();
        return codes.OrderByDescending(o => o.CreatedAt).First();
    }

    [Fact]
    public async Task A_password_only_tenant_mails_an_approval_code_and_accepts_it_and_trusts_the_device()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();

        var code = await MailedApprovalCodeAsync(host, tenant, user);

        var stored = await LatestCodeAsync(user.Email);
        stored.Purpose.Should().Be(OtpPurposes.DeviceApproval);
        stored.TenantSlug.Should().Be(tenant);
        stored.UserId.Should().Be(user.Id);

        var verify = await VerifyCodeAsync(host, tenant, user.Email, code);

        verify.StatusCode.Should().Be(HttpStatusCode.OK, await verify.Content.ReadAsStringAsync(Ct));
        host.Gate.Trusted.Should().ContainKey(user.Id);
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
        var code = await MailedApprovalCodeAsync(host, a, user);

        var elsewhere = await VerifyCodeAsync(host, b, user.Email, code);
        elsewhere.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Gate.Trusted.Should().BeEmpty();

        var stored = await LatestCodeAsync(user.Email);
        stored.Attempts.Should().Be(0, "a request from another tenant does not use up the code's attempts");
        stored.Consumed.Should().BeFalse();

        var here = await VerifyCodeAsync(host, a, user.Email, code);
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
        await SeedCodeAsync(other.Email, OtpPurposes.DeviceApproval, tenant, issuedTo.Id);

        var verify = await VerifyCodeAsync(host, tenant, other.Email, ApprovalCode);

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
        var code = await MailedApprovalCodeAsync(host, tenant, user);

        for (var i = 0; i < 5; i++)
        {
            (await VerifyCodeAsync(host, tenant, user.Email, "000000")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        (await LatestCodeAsync(user.Email)).Attempts.Should().BeGreaterThanOrEqualTo(5);
        var capped = await VerifyCodeAsync(host, tenant, user.Email, code);
        capped.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the right code is refused once the attempts are spent");
        host.Gate.Trusted.Should().BeEmpty();

        var late = await MemberAsync((await RoleAsync()).Id, tenant);
        await SeedCodeAsync(late.Email, OtpPurposes.DeviceApproval, tenant, late.Id, DateTime.UtcNow.AddMinutes(-1));
        var expired = await VerifyCodeAsync(host, tenant, late.Email, ApprovalCode);
        expired.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        host.Gate.Trusted.Should().BeEmpty();
    }

    [Fact]
    public async Task A_wrong_approval_code_and_an_unknown_address_answer_the_same_on_a_password_only_tenant()
    {
        var host = NewApprovalHost();
        var (tenant, user) = await PasswordOnlyMemberAsync();
        await MailedApprovalCodeAsync(host, tenant, user);

        var wrong = await VerifyCodeAsync(host, tenant, user.Email, "000000");
        var unknown = await VerifyCodeAsync(host, tenant, $"nobody{Guid.NewGuid():N}@example.com", "000000");

        wrong.StatusCode.Should().Be(unknown.StatusCode, "the status does not say whether an approval code is pending");
        (await wrong.Content.ReadAsStringAsync(Ct)).Should().Be(await unknown.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_sign_in_code_requested_by_email_records_its_purpose_and_tenant()
    {
        var host = NewApprovalHost();
        var role = await RoleAsync();
        var tenant = await TenantAsync(new TenantSignInPolicy());
        var user = await MemberAsync(role.Id, tenant);

        var request = await ApprovalClient(host, tenant).PostAsJsonAsync("/api/auth/otp/request", new { email = user.Email }, Ct);
        request.StatusCode.Should().Be(HttpStatusCode.OK);

        var stored = await LatestCodeAsync(user.Email);
        stored.Purpose.Should().Be(OtpPurposes.SignIn);
        stored.TenantSlug.Should().Be(tenant);
    }
}
