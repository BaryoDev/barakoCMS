using System.Security.Claims;
using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// The signing key is resolved when the host is registered: the <c>JWT:Key</c> configuration value,
/// else the <c>JWT__Key</c> environment value when that is blank. The environment read is handed to
/// the registration, so nothing here writes a process variable, which every host started in parallel
/// would see.
/// </summary>
public class JwtKeyRegistrationTests
{
    private const string FromEnvironment = "environment-held-signing-key-at-least-32-chars"; // allow-secret
    private const string Later = "later-environment-signing-key-at-least-32-chars"; // allow-secret
    private const string FromConfig = "configuration-held-signing-key-at-least-32-chars"; // allow-secret

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private static IServiceCollection Register(IConfiguration config, Func<string, string?> environment)
    {
        var services = new ServiceCollection().AsDevelopmentHost();
        ServiceCollectionExtensions.AddJwtAndApiKeyAuth(services, config, environment);
        return services;
    }

    private static ServiceProvider Provider(IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(config);
        services.AddLogging();
        ServiceCollectionExtensions.AddHostOwnedTokenKey(services);
        return services.BuildServiceProvider();
    }

    private static string Mint(IServiceProvider provider) =>
        provider.GetRequiredService<IJwtMinter>().Mint(null, DateTime.UtcNow.AddMinutes(5), [new Claim("UserId", "u")]);

    /// <summary>
    /// The bearer options as this repo's registration leaves them. The options factory is not used:
    /// FastEndpoints' own configure step for the scheme needs its process-wide service resolver,
    /// which a class with no collection must not set. Only the step <c>AddHostOwnedTokenKey</c>
    /// registers is run, on options of their own.
    /// </summary>
    private static JwtBearerOptions BearerOptionsFromThisHostsPostConfigure(IServiceProvider provider)
    {
        var options = new JwtBearerOptions();
        provider.GetServices<IPostConfigureOptions<JwtBearerOptions>>()
            .OfType<PostConfigureOptions<JwtBearerOptions, IConfiguration, JwtKeyFallback>>()
            .Should().ContainSingle("the registration adds one step for the bearer key")
            .Which.PostConfigure(JwtBearerDefaults.AuthenticationScheme, options);
        return options;
    }

    private static async Task<bool> VerifiesWithAsync(string token, string key)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new TokenValidationParameters
            {
                IssuerSigningKey = new SymmetricSecurityKey(JwtKeySource.Bytes(key)),
                ValidateIssuer = false,
                ValidateAudience = false,
            });
        return result.IsValid;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_configuration_key_with_the_environment_value_present_registers(string? blank)
    {
        var services = new ServiceCollection().AsDevelopmentHost();

        var register = () => ServiceCollectionExtensions.AddJwtAndApiKeyAuth(
            services, Config(("JWT:Key", blank)), _ => FromEnvironment);

        register.Should().NotThrow();
        services.Single(d => d.ServiceType == typeof(JwtKeyFallback)).ImplementationInstance
            .Should().BeOfType<JwtKeyFallback>().Which.Value.Should().Be(FromEnvironment);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_configuration_key_and_a_blank_environment_value_refuse_to_register(string? blank)
    {
        var register = () => ServiceCollectionExtensions.AddJwtAndApiKeyAuth(
            new ServiceCollection().AsDevelopmentHost(), Config(("JWT:Key", blank)), _ => blank);

        register.Should().Throw<InvalidOperationException>().WithMessage("*JWT:Key must be configured*");
    }

    [Fact]
    public async Task The_environment_is_asked_once_for_JWT__Key_and_a_later_change_does_not_reach_the_host()
    {
        var config = Config(("JWT:Key", ""));
        var asked = new List<string>();
        string? held = FromEnvironment;
        var services = Register(config, name =>
        {
            asked.Add(name);
            return held;
        });
        held = Later;

        using var provider = Provider(services, config);
        var token = Mint(provider);
        var options = BearerOptionsFromThisHostsPostConfigure(provider);

        asked.Should().Equal("JWT__Key");
        (await VerifiesWithAsync(token, FromEnvironment)).Should().BeTrue("the value held when the host was registered signs");
        (await VerifiesWithAsync(token, Later)).Should().BeFalse("a value set after that does not");
        options.TokenValidationParameters.IssuerSigningKey.Should().BeOfType<SymmetricSecurityKey>()
            .Which.Key.Should().Equal(JwtKeySource.Bytes(FromEnvironment), "bearer validation uses the registered value too");
    }

    [Fact]
    public async Task A_key_in_the_configuration_signs_before_the_registered_environment_value()
    {
        var config = Config(("JWT:Key", FromConfig));
        using var provider = Provider(Register(config, _ => FromEnvironment), config);

        var token = Mint(provider);

        (await VerifiesWithAsync(token, FromConfig)).Should().BeTrue();
        (await VerifiesWithAsync(token, FromEnvironment)).Should().BeFalse();
    }

    [Fact]
    public void An_action_link_is_signed_with_the_registered_value_when_the_configuration_key_is_blank()
    {
        var now = DateTimeOffset.UtcNow;
        var entry = Guid.NewGuid();
        var enabled = ("Workflows:ActionLinks:Enabled", (string?)"true");
        ActionLinkTokenIssuer IssuerOn(string? configured, JwtKeyFallback fallback) =>
            new(Config(("JWT:Key", configured), enabled), new TenantContext(), fallback);

        var link = IssuerOn("", new JwtKeyFallback(FromEnvironment)).Issue(entry, "Approve", Guid.NewGuid(), "Submitted", now);

        link.Should().NotBeNullOrEmpty();
        var read = IssuerOn(FromEnvironment, JwtKeyFallback.None).Read(link!, now);
        read.Should().NotBeNull("the same key in another host's configuration reads it");
        read!.ContentId.Should().Be(entry);
        IssuerOn(Later, JwtKeyFallback.None).Read(link!, now).Should().BeNull();
    }

    [Fact]
    public void A_fallback_does_not_print_its_key()
    {
        var fallback = new JwtKeyFallback(FromEnvironment);

        fallback.ToString().Should().NotContain(FromEnvironment);
        $"{fallback}".Should().NotContain(FromEnvironment);
    }
}
