using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;

namespace BarakoCMS.Tests;

/// <summary>
/// The key the deployment configured comes from the host's own configuration. EMAIL_API_KEY is in
/// it under its own name, so a send never reaches for the process environment, which another host
/// in the same process may have changed.
/// </summary>
public class EmailSettingsProviderTests
{
    private const string FromTheHost = "key_from_this_hosts_configuration";
    private const string Other = "another_key_in_the_same_configuration";

    /// <summary>A provider over nothing stored, so only the configuration can supply a key.</summary>
    private static IEmailSettingsProvider ProviderOn(Dictionary<string, string?> settings) =>
        new EmailSettingsProvider(
            Substitute.For<IQuerySession>(),
            Substitute.For<ISecretProtector>(),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            NullLogger<EmailSettingsProvider>.Instance);

    [Fact]
    public async Task A_host_with_EMAIL_API_KEY_in_its_configuration_uses_it()
    {
        var resolved = await ProviderOn(new() { ["EMAIL_API_KEY"] = FromTheHost })
            .GetAsync(TestContext.Current.CancellationToken);

        resolved.ApiKey.Should().Be(FromTheHost);
        resolved.ApiKeySource.Should().Be(EmailSettingSource.Configuration);
    }

    [Fact]
    public async Task A_host_with_no_key_in_its_configuration_resolves_none()
    {
        // The process environment is not touched here: the provider is handed a configuration and
        // reads nothing else, and the architecture scan fails if a send path reads the environment.
        var resolved = await ProviderOn([]).GetAsync(TestContext.Current.CancellationToken);

        resolved.ApiKey.Should().BeNull();
        resolved.ApiKeySource.Should().Be(EmailSettingSource.None);
    }

    [Fact]
    public async Task Email_ApiKey_still_beats_EMAIL_API_KEY_in_the_same_configuration()
    {
        var resolved = await ProviderOn(new() { ["Email:ApiKey"] = FromTheHost, ["EMAIL_API_KEY"] = Other })
            .GetAsync(TestContext.Current.CancellationToken);

        resolved.ApiKey.Should().Be(FromTheHost);
    }
}
