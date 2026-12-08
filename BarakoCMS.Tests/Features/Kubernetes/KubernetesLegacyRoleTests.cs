using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using barakoCMS.Models;
using BarakoCMS.Kubernetes;
using BarakoCMS.Testing;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BarakoCMS.Tests.Features.Kubernetes;

/// <summary>
/// The names the cluster route accepts when <c>Auth:LegacyRoleFallback</c> is on, pinned from the
/// module's own side. The core's gate scan only reads core's routes, and the seeded Admin role holds
/// the capability, so a caller with the stored role passes whether or not the names are declared.
/// Here the caller has no stored role at all, so only the declared names can let it in.
/// </summary>
[Collection("IntegrationSerial")]
public class KubernetesLegacyRoleTests : IClassFixture<KubernetesLegacyRoleTests.Host>
{
    private const string Route = "/api/monitoring/k8s";

    // The issuer and audience BarakoTestHost signs and validates with.
    private const string Issuer = "BarakoCMS.Testing";

    public sealed class Host : BarakoTestHost
    {
        public Host() : base(o =>
        {
            o.Modules.Add(new KubernetesModule());
            o.Settings["JWT:Key"] = IntegrationTestFixture.JwtKey;
            o.Settings["Auth:LegacyRoleFallback"] = "true";
        })
        {
        }
    }

    private readonly Host _host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public KubernetesLegacyRoleTests(Host host) => _host = host;

    [Theory]
    [InlineData("Admin")]
    [InlineData("SuperAdmin")]
    public async Task A_caller_with_only_a_legacy_role_name_and_no_stored_role_is_let_in(string roleName)
    {
        var client = await CallerNamedAsync(roleName);

        var response = await client.GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task A_caller_with_another_role_name_and_no_stored_role_is_refused()
    {
        var client = await CallerNamedAsync("Operator");

        var response = await client.GetAsync(Route, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "only the names the route declared are honoured");
    }

    private async Task<HttpClient> CallerNamedAsync(string tokenRoleName)
    {
        var userId = Guid.NewGuid();
        await using (var session = _host.OpenSession())
        {
            session.Store(new User
            {
                Id = userId,
                Username = $"legacy-{userId:N}"[..20],
                Email = $"legacy-{userId:N}@example.com",
                RoleIds = [],
            });
            await session.SaveChangesAsync(Ct);
        }

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new(JwtRegisteredClaimNames.Iat, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("UserId", userId.ToString()),
            new("Username", $"legacy-{userId:N}"[..20]),
            new("tenant", Tenant.DefaultSlug),
            new(ClaimTypes.Role, tokenRoleName),
        };
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.ASCII.GetBytes(IntegrationTestFixture.JwtKey)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: Issuer, audience: Issuer, claims: claims,
            expires: DateTime.UtcNow.AddHours(1), signingCredentials: credentials));

        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}
