using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints.Security;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A host mints and validates its own tokens, whatever another host in the process did (#1408).
/// </summary>
/// <remarks>
/// FastEndpoints keeps the validation key and the service resolver in process-wide statics, which the
/// last host to start owns. Each test here starts hosts on the fixture's database with a signing key of
/// their own and shows what one host does with the other's token, or with a disposed neighbour.
/// Serial, because the last test turns the resolver repair off and disposes a host the static points at.
/// </remarks>
[Collection("Integration1")]
public class HostOwnedTokenTests(IntegrationTestFixture factory)
{
    private const string FirstKey = "first-host-signing-key-that-is-at-least-32-chars"; // allow-secret
    private const string SecondKey = "second-host-signing-key-that-is-at-least-32-chars"; // allow-secret

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> HostWithKey(string key)
    {
        var host = factory.WithSetting("JWT:Key", key);
        _ = host.Services;
        return host;
    }

    private async Task<Guid> StoredUserAsync()
    {
        using var scope = factory.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        var id = Guid.NewGuid();
        session.Store(new User { Id = id, Username = $"own-{id:n}", Email = $"own-{id:n}@example.com", RoleIds = [] });
        await session.SaveChangesAsync(Ct);
        return id;
    }

    private static string MintOn(WebApplicationFactory<Program> host, Guid userId)
    {
        var config = host.Services.GetRequiredService<IConfiguration>();
        return host.Services.GetRequiredService<IJwtMinter>().Mint(
            config["JWT:Audience"],
            DateTime.UtcNow.AddMinutes(5),
            [
                new Claim("UserId", userId.ToString()),
                new Claim("Username", $"own-{userId:n}"),
                new Claim("tenant", Tenant.DefaultSlug),
                new Claim(ClaimTypes.Role, "User"),
            ]);
    }

    private static async Task<HttpStatusCode> WhoAmIAsync(WebApplicationFactory<Program> host, string token)
    {
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.GetAsync("/api/me", Ct);
        return response.StatusCode;
    }

    [Fact]
    public async Task Two_hosts_with_different_signing_keys_each_accept_only_their_own_tokens()
    {
        var userId = await StoredUserAsync();
        var first = HostWithKey(FirstKey);
        var second = HostWithKey(SecondKey);
        var firstToken = MintOn(first, userId);
        var secondToken = MintOn(second, userId);

        var results = new[]
        {
            await WhoAmIAsync(first, firstToken),
            await WhoAmIAsync(second, secondToken),
            await WhoAmIAsync(first, secondToken),
            await WhoAmIAsync(second, firstToken),
        };

        results.Should().HaveCount(4);
        results.Should().Equal(
            HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_host_still_mints_and_accepts_a_token_after_another_host_is_disposed()
    {
        var userId = await StoredUserAsync();
        var first = HostWithKey(FirstKey);
        var second = HostWithKey(SecondKey);

        using (FastEndpointsResolver.WithoutRepair())
        {
            second.Dispose();
            FastEndpointsResolver.IsUsable().Should().BeFalse(
                "the second host started last, so the static resolver points at it, and it is disposed");

            var token = MintOn(first, userId);
            var status = await WhoAmIAsync(first, token);

            status.Should().Be(HttpStatusCode.OK, "the first host signs and validates without the static resolver");
        }
    }

    [Fact]
    public void A_host_registers_no_JwtCreationOptions_for_the_minter_to_ignore()
    {
        var services = factory.Services;

        services.GetServices<IConfigureOptions<JwtCreationOptions>>().Should().HaveCount(0);
        services.GetServices<IPostConfigureOptions<JwtCreationOptions>>().Should().HaveCount(0);
        services.GetServices<IOptionsChangeTokenSource<JwtCreationOptions>>().Should().HaveCount(0);
        services.GetRequiredService<IOptions<JwtCreationOptions>>().Value.SigningKey
            .Should().BeNull("the minter reads JWT:Key, so nothing configured a signing key for JwtBearer to use");
    }

    [Fact]
    public void The_options_check_sees_a_JwtCreationOptions_registration_when_there_is_one()
    {
        var services = new ServiceCollection();
        services.Configure<JwtCreationOptions>(o => o.SigningKey = "x");
        using var provider = services.BuildServiceProvider();

        provider.GetServices<IConfigureOptions<JwtCreationOptions>>().Should().HaveCount(1);
    }

    [Fact]
    public void A_key_made_weak_in_the_host_configuration_is_refused_when_minting_and_when_the_bearer_options_are_built()
    {
        // The startup guard read the key as it was when AddBarakoCMS ran. The key is checked again
        // where it is used, so a weak key set on the host's configuration afterwards is refused.
        var host = HostWithKey(FirstKey);
        var config = host.Services.GetRequiredService<IConfiguration>();
        var original = config["JWT:Key"];
        try
        {
            config["JWT:Key"] = "too-short"; // allow-secret

            var mint = () => MintOn(host, Guid.NewGuid());
            mint.Should().Throw<InvalidOperationException>().WithMessage("*JWT:Key*");

            var build = () => host.Services.GetRequiredService<IOptionsFactory<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>()
                .Create(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme);
            build.Should().Throw<InvalidOperationException>().WithMessage("*JWT:Key*");
        }
        finally
        {
            config["JWT:Key"] = original;
        }
    }

    /// <summary>
    /// A host whose process environment held <paramref name="registered"/> as <c>JWT__Key</c> when it
    /// was registered, then has its configuration key blanked and the variable set to
    /// <paramref name="later"/>. The variable is put back when <paramref name="act"/> returns.
    /// </summary>
    private async Task WithKeyRegisteredThenEnvironmentChangedAsync(
        string registered, string later, IDictionary<string, string?> settings, Func<WebApplicationFactory<Program>, Task> act)
    {
        var original = Environment.GetEnvironmentVariable("JWT__Key");
        try
        {
            Environment.SetEnvironmentVariable("JWT__Key", registered);
            var host = factory.WithSettings(settings);
            _ = host.Services;

            var config = host.Services.GetRequiredService<IConfiguration>();
            config["JWT:Key"] = "";
            Environment.SetEnvironmentVariable("JWT__Key", later);

            await act(host);
        }
        finally
        {
            Environment.SetEnvironmentVariable("JWT__Key", original);
        }
    }

    private static async Task<bool> VerifiesWithAsync(string token, string key)
    {
        var result = await new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(JwtKeySource.Bytes(key)),
                ValidateIssuer = false,
                ValidateAudience = false,
            });
        return result.IsValid;
    }

    [Fact]
    public async Task A_host_signs_and_validates_with_the_key_registered_for_it_and_a_later_change_to_the_process_environment_does_not_reach_it()
    {
        await WithKeyRegisteredThenEnvironmentChangedAsync(FirstKey, SecondKey, new Dictionary<string, string?>(), async host =>
        {
            var token = MintOn(host, Guid.NewGuid());

            (await VerifiesWithAsync(token, FirstKey)).Should().BeTrue("the key in the process environment when the host was registered signs");
            (await VerifiesWithAsync(token, SecondKey)).Should().BeFalse("a variable set after that does not");

            var options = host.Services.GetRequiredService<IOptionsFactory<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>>()
                .Create(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme);
            var signingKey = options.TokenValidationParameters.IssuerSigningKey
                .Should().BeOfType<Microsoft.IdentityModel.Tokens.SymmetricSecurityKey>().Subject;
            signingKey.Key.Should().Equal(JwtKeySource.Bytes(FirstKey), "bearer validation uses the registered key too");
        });
    }

    private WebApplicationFactory<Program> ActionLinkHost(string key)
    {
        var host = factory.WithSettings(new Dictionary<string, string?>
        {
            ["JWT:Key"] = key,
            [ActionLinkTokenIssuer.EnabledKey] = "true",
        });
        _ = host.Services;
        return host;
    }

    private static string? IssueOn(WebApplicationFactory<Program> host, Guid entry, DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ActionLinkTokenIssuer>()
            .Issue(entry, "Approve", Guid.NewGuid(), "Submitted", now);
    }

    private static Guid? ReadOn(WebApplicationFactory<Program> host, string token, DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<ActionLinkTokenIssuer>().Read(token, now)?.ContentId;
    }

    [Fact]
    public void Two_hosts_with_different_signing_keys_each_read_only_their_own_action_links()
    {
        var first = ActionLinkHost(FirstKey);
        var second = ActionLinkHost(SecondKey);
        var now = DateTimeOffset.UtcNow;
        var entry = Guid.NewGuid();
        var firstLink = IssueOn(first, entry, now);
        var secondLink = IssueOn(second, entry, now);

        firstLink.Should().NotBeNullOrEmpty();
        secondLink.Should().NotBeNullOrEmpty();
        ReadOn(first, firstLink!, now).Should().Be(entry, "a host reads what it issued");
        ReadOn(second, secondLink!, now).Should().Be(entry, "a host reads what it issued");
        ReadOn(first, secondLink!, now).Should().BeNull();
        ReadOn(second, firstLink!, now).Should().BeNull();
    }

    [Fact]
    public async Task A_host_issues_action_links_from_the_key_registered_for_it_and_a_later_change_to_the_process_environment_does_not_reach_it()
    {
        var registeredReader = ActionLinkHost(FirstKey);
        var laterReader = ActionLinkHost(SecondKey);
        var now = DateTimeOffset.UtcNow;
        var entry = Guid.NewGuid();

        await WithKeyRegisteredThenEnvironmentChangedAsync(
            FirstKey,
            SecondKey,
            new Dictionary<string, string?> { [ActionLinkTokenIssuer.EnabledKey] = "true" },
            host =>
            {
                var link = IssueOn(host, entry, now);

                link.Should().NotBeNullOrEmpty("the host still has the key it was registered with");
                ReadOn(registeredReader, link!, now).Should().Be(entry, "the link is signed with the registered key");
                ReadOn(laterReader, link!, now).Should().BeNull("it is not signed with a key set in the environment afterwards");
                return Task.CompletedTask;
            });
    }
}
