using FluentAssertions;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Kubernetes;

namespace BarakoCMS.Tests;

/// <summary>
/// A cluster monitoring switch saved through the settings API on a host that does not load the
/// module. The startup warning reads configuration only, so this is the notice that covers the row.
/// </summary>
[Collection("Integration1")]
public class StoredKubernetesSettingNoticeTests
{
    private const string Key = "Kubernetes__Enabled";

    private readonly IntegrationTestFixture _fixture;

    public StoredKubernetesSettingNoticeTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CapturingLogger : ILogger<StoredKubernetesSettingNotice>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    private async Task<(bool Reported, CapturingLogger Log)> RunAsync(
        string? stored, bool moduleLoaded = false, string? configured = null)
    {
        var store = _fixture.Services.GetRequiredService<IDocumentStore>();
        await SetStoredAsync(store, stored);
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Kubernetes:Enabled"] = configured })
                .Build();
            IBarakoModule[] modules = moduleLoaded ? [new KubernetesModule()] : [];
            var log = new CapturingLogger();

            var reported = await new StoredKubernetesSettingNotice(store, config, modules, log).ReportAsync(Ct);

            return (reported, log);
        }
        finally
        {
            await SetStoredAsync(store, null);
        }
    }

    private static async Task SetStoredAsync(IDocumentStore store, string? value)
    {
        await using var session = store.LightweightSession();
        session.DeleteWhere<SystemSetting>(s => s.Key == Key);
        if (value is not null)
            session.Store(new SystemSetting { Id = Guid.NewGuid(), Key = Key, Value = value });
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_saved_switch_on_a_host_without_the_module_logs_the_warning_once()
    {
        var (reported, log) = await RunAsync("true");

        reported.Should().BeTrue();
        var warning = log.Lines.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Text.Should().Be(KubernetesModuleCheck.Warning).And.Contain("BarakoCMS.Kubernetes");
    }

    [Theory]
    [InlineData("false")]
    [InlineData("not a boolean")]
    [InlineData(null)]
    public async Task A_saved_switch_that_is_off_or_missing_logs_nothing(string? stored)
    {
        var (reported, log) = await RunAsync(stored);

        reported.Should().BeFalse();
        log.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_that_loads_the_module_logs_nothing()
    {
        var (reported, log) = await RunAsync("true", moduleLoaded: true);

        reported.Should().BeFalse();
        log.Lines.Should().BeEmpty();
    }

    [Fact]
    public async Task The_switch_in_configuration_is_left_to_the_startup_warning()
    {
        var (reported, log) = await RunAsync("true", configured: "true");

        reported.Should().BeFalse("the startup warning already said it, and it is said once");
        log.Lines.Should().BeEmpty();
    }

    [Fact]
    public void The_notice_runs_with_the_host()
    {
        _fixture.Services.GetServices<IHostedService>()
            .Should().Contain(s => s is StoredKubernetesSettingNotice);
    }
}
