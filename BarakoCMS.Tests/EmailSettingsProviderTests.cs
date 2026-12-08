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
/// it under its own name, so a host with none must not borrow the key from the process environment
/// that another host in the same process was started with.
/// </summary>
public class EmailSettingsProviderTests
{
    private const string FromTheHost = "key_from_this_hosts_configuration";
    private const string FromTheProcess = "key_from_the_process_environment";

    /// <summary>A provider over nothing stored, so only the configuration can supply a key.</summary>
    private static IEmailSettingsProvider ProviderOn(Dictionary<string, string?> settings) =>
        new EmailSettingsProvider(
            Substitute.For<IQuerySession>(),
            Substitute.For<ISecretProtector>(),
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            NullLogger<EmailSettingsProvider>.Instance);

    [Fact]
    public async Task A_host_with_EMAIL_API_KEY_in_its_configuration_uses_it_and_not_the_process_environments()
    {
        var before = Environment.GetEnvironmentVariable("EMAIL_API_KEY");
        Environment.SetEnvironmentVariable("EMAIL_API_KEY", FromTheProcess);
        try
        {
            var resolved = await ProviderOn(new() { ["EMAIL_API_KEY"] = FromTheHost })
                .GetAsync(TestContext.Current.CancellationToken);

            resolved.ApiKey.Should().Be(FromTheHost);
            resolved.ApiKeySource.Should().Be(EmailSettingSource.Configuration);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EMAIL_API_KEY", before);
        }
    }

    [Fact]
    public async Task A_host_with_no_key_in_its_configuration_resolves_none_whatever_the_process_environment_holds()
    {
        var before = Environment.GetEnvironmentVariable("EMAIL_API_KEY");
        Environment.SetEnvironmentVariable("EMAIL_API_KEY", FromTheProcess);
        try
        {
            var resolved = await ProviderOn([]).GetAsync(TestContext.Current.CancellationToken);

            resolved.ApiKey.Should().BeNull();
            resolved.ApiKeySource.Should().Be(EmailSettingSource.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("EMAIL_API_KEY", before);
        }
    }

    [Fact]
    public async Task Email_ApiKey_still_beats_EMAIL_API_KEY_in_the_same_configuration()
    {
        var resolved = await ProviderOn(new() { ["Email:ApiKey"] = FromTheHost, ["EMAIL_API_KEY"] = FromTheProcess })
            .GetAsync(TestContext.Current.CancellationToken);

        resolved.ApiKey.Should().Be(FromTheHost);
    }
}
