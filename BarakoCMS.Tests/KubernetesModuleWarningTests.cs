// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using System.Collections.Concurrent;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Modules;
using BarakoCMS.Kubernetes;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A host that switches cluster monitoring on without the module that serves it upgrades onto a
/// route that is gone. The log has to say so, once, and name the package.
/// </summary>
[Collection(nameof(GlobalLoggerCollection))]
public class KubernetesModuleWarningTests
{
    private static List<LogEvent> Boot(string? enabled, bool moduleLoaded = false, string? enabledList = null)
    {
        var pairs = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=none",
            ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
        };
        if (enabled is not null) pairs["Kubernetes:Enabled"] = enabled;
        if (enabledList is not null) pairs["BarakoCMS:Modules:Enabled"] = enabledList;

        var sink = new CollectingSink();
        using (sink.Installed())
        {
            Host.AddBarakoCMS(new ServiceCollection().AsDevelopmentHost(), new ConfigurationBuilder().AddInMemoryCollection(pairs).Build(),
                m =>
                {
                    m.Discover = false;
                    if (moduleLoaded) m.Add(new KubernetesModule());
                    if (enabledList is not null) m.Add(new OtherModule());
                });
        }
        return sink.Events.ToList();
    }

    private sealed class OtherModule : IBarakoModule
    {
        public string Name => "Other";
    }

    private static bool IsTheWarning(LogEvent e) =>
        e.Level == LogEventLevel.Warning && e.RenderMessage().Contains(KubernetesModuleCheck.Warning, StringComparison.Ordinal);

    [Fact]
    public void The_switch_on_without_the_module_logs_one_warning_naming_the_package_and_the_setting()
    {
        var events = Boot("true");

        var warning = events.Where(IsTheWarning).Should().ContainSingle("a host starts once and says so once").Subject;
        warning.RenderMessage().Should().Contain("BarakoCMS.Kubernetes").And.Contain("Kubernetes:Enabled")
            .And.Contain("/api/monitoring/k8s");
    }

    [Fact]
    public void The_switch_on_with_the_module_loaded_logs_nothing()
    {
        Boot("true", moduleLoaded: true).Should().NotContain(e => IsTheWarning(e));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("not a boolean")]
    public void The_switch_off_or_unset_logs_nothing(string? enabled)
    {
        Boot(enabled).Should().NotContain(e => IsTheWarning(e));
    }

    [Fact]
    public void A_module_that_is_installed_but_left_off_the_enabled_list_still_warns()
    {
        // The control for the test above: with the module added, an enabled list that names only
        // another module leaves it off, so it is not running and the route is not served.
        var events = Boot("true", moduleLoaded: true, enabledList: "Other");

        events.Where(IsTheWarning).Should().ContainSingle();
    }

    [Fact]
    public void The_name_core_looks_for_is_the_name_the_module_states()
    {
        IBarakoModule module = new KubernetesModule();

        module.Name.Should().Be(KubernetesModuleCheck.ModuleName);
        module.PackageId.Should().Be(KubernetesModuleCheck.PackageId);
    }

    /// <summary>
    /// The Serilog logger is process-wide and other classes call <c>AddBarakoCMS</c> in parallel, so
    /// only events raised inside <see cref="Installed"/>'s async-local scope are kept.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private const string Marker = "KubernetesModuleWarningTest";
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly ConcurrentQueue<LogEvent> _events = new();

        public IReadOnlyCollection<LogEvent> Events => _events;

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.Properties.TryGetValue(Marker, out var value)
                && value is ScalarValue { Value: string id } && id == _id)
            {
                _events.Enqueue(logEvent);
            }
        }

        public IDisposable Installed()
        {
            var previous = Log.Logger;
            Log.Logger = new LoggerConfiguration().Enrich.FromLogContext().WriteTo.Sink(this).CreateLogger();
            return new Restore(previous, LogContext.PushProperty(Marker, _id));
        }

        private sealed class Restore(Serilog.ILogger previous, IDisposable scope) : IDisposable
        {
            public void Dispose()
            {
                scope.Dispose();
                Log.Logger = previous;
            }
        }
    }
}
