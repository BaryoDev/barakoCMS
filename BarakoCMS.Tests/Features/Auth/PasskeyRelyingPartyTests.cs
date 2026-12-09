using barakoCMS.Infrastructure.Auth.Passkeys;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BarakoCMS.Tests.Features.Auth;

/// <summary>
/// Where the relying party comes from (#854). It comes from configuration alone: the request's Host
/// header is the caller's, so it is never an origin, and a setting that is not a usable value turns
/// passkeys off and names itself in the log.
/// </summary>
public class PasskeyRelyingPartyTests
{
    private sealed class ListLogger : ILogger<PasskeyRelyingParty>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static (PasskeyRelyingParty Party, ListLogger Log) Party(params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value)).ToList())
            .Build();
        var log = new ListLogger();
        return (new PasskeyRelyingParty(config, log), log);
    }

    [Fact]
    public void Nothing_set_means_no_passkeys()
    {
        var (party, log) = Party();

        party.IsAvailable().Should().BeFalse();
        party.Problems().Should().BeEmpty("nothing is set, so nothing is wrong");
        log.Lines.Should().BeEmpty();
    }

    [Fact]
    public void The_public_url_alone_is_enough()
    {
        var (party, _) = Party(("App:BaseUrl", "https://cms.example.com/"));

        party.IsAvailable().Should().BeTrue();
    }

    [Fact]
    public void Origins_alone_are_not_enough_without_an_id()
    {
        var (party, _) = Party(("Passkeys:Origins:0", "https://cms.example.com"));

        party.IsAvailable().Should().BeFalse("the id comes from RpId or App:BaseUrl, never from the request");
    }

    [Fact]
    public void An_origin_may_be_a_subdomain_of_the_id()
    {
        var (party, _) = Party(
            ("Passkeys:RpId", "example.com"), ("Passkeys:Origins:0", "https://console.example.com"), ("Passkeys:Origins:1", "https://example.com/"));

        party.IsAvailable().Should().BeTrue();
    }

    [Fact]
    public void Plain_http_is_for_localhost_only()
    {
        Party(("Passkeys:RpId", "localhost"), ("Passkeys:Origins:0", "http://localhost:3000")).Party.IsAvailable().Should().BeTrue();
        Party(("Passkeys:RpId", "cms.example.com"), ("Passkeys:Origins:0", "http://cms.example.com")).Party.IsAvailable().Should().BeFalse();
    }

    [Theory]
    [InlineData("Passkeys:Origins:0", "not a url", "Passkeys:Origins")]
    [InlineData("Passkeys:Origins:0", "https://cms.example.com/console", "Passkeys:Origins")]
    [InlineData("Passkeys:Origins:0", "https://other.example.org", "Passkeys:Origins")]
    [InlineData("Passkeys:RpId", "https://cms.example.com", "Passkeys:RpId")]
    [InlineData("Passkeys:RpId", "has space", "Passkeys:RpId")]
    [InlineData("App:BaseUrl", "cms.example.com", "App:BaseUrl")]
    public void A_bad_value_turns_passkeys_off_without_throwing_and_names_the_setting(string key, string value, string named)
    {
        var (party, log) = Party(("App:BaseUrl", "https://cms.example.com"), (key, value));

        var available = () => party.IsAvailable();

        available.Should().NotThrow().Which.Should().BeFalse();
        party.Problems().Should().ContainSingle().Which.Should().Contain(named);
        party.For().Should().BeNull();
        log.Lines.Should().ContainSingle("the same problem is logged once, not on every request").Which.Should().Contain(named);
    }

    [Fact]
    public void The_default_tenant_is_off_until_the_deployment_turns_it_on()
    {
        Party().Party.EnabledForDefaultTenant().Should().BeFalse();
        Party(("Passkeys:Enabled", "true")).Party.EnabledForDefaultTenant().Should().BeTrue();
        Party(("Passkeys:Enabled", "yes please")).Party.EnabledForDefaultTenant().Should().BeFalse();
    }
}
