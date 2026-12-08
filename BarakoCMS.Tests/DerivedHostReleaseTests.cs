using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace BarakoCMS.Tests;

/// <summary>
/// A host a test derives from the shared fixture is disposed once its class is done, and
/// FastEndpoints' static resolver is not left on it (#1171).
/// </summary>
/// <remarks>
/// Undisposed, each derived host kept Marten, Wolverine and the hosted services polling on unpooled
/// connections for the rest of the run, which wedged the full suite against the Docker port-forward.
/// <para>
/// Serial, because two tests put a logger of their own on Serilog's static <c>Log.Logger</c>.
/// </para>
/// </remarks>
[Collection("IntegrationSerial")]
public class DerivedHostReleaseTests(IntegrationTestFixture fixture)
{
    private const string AnotherClass = "Some.Other.Class";

    private static string ThisClass => typeof(DerivedHostReleaseTests).FullName!;

    [Fact]
    public void A_host_a_class_derived_is_disposed_once_another_class_derives_one()
    {
        var host = fixture.WithSetting("Release:Probe", "one");
        var services = host.Services;
        fixture.LiveDerivedHosts(ThisClass).Should().BeGreaterThan(0, "the host was derived by this class, so the count below means something");

        var released = fixture.ReleaseDerivedHostsExcept(AnotherClass);

        released.Should().BeGreaterThan(0);
        fixture.LiveDerivedHosts(ThisClass).Should().Be(0);
        var probe = () => services.GetRequiredService<IServiceProvider>();
        probe.Should().Throw<ObjectDisposedException>("a derived host left up keeps polling the shared database");
    }

    [Fact]
    public void A_released_host_handed_out_again_names_the_class_that_built_it()
    {
        var host = fixture.WithSetting("Release:Probe", "six");
        _ = host.Services;

        fixture.ReleaseDerivedHostsExcept(AnotherClass);

        var services = () => host.Services;
        services.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{ThisClass}*{AnotherClass}*WithRunScopedHost*")
            .Which.Should().NotBeOfType<ObjectDisposedException>();
        var client = () => host.CreateClient();
        var neverStarted = fixture.WithSetting("Release:Probe", "seven");
        fixture.ReleaseDerivedHostsExcept(AnotherClass);
        var startAfterRelease = () => neverStarted.CreateClient();
        startAfterRelease.Should().Throw<InvalidOperationException>()
            .WithMessage("*WithRunScopedHost*")
            .Which.Should().NotBeOfType<ObjectDisposedException>();
        client.Should().Throw<InvalidOperationException>()
            .WithMessage("*WithRunScopedHost*")
            .Which.Should().NotBeOfType<ObjectDisposedException>();
    }

    [Fact]
    public void A_host_a_class_is_still_using_is_not_disposed()
    {
        var host = fixture.WithSetting("Release:Probe", "two");
        _ = host.Services;

        fixture.ReleaseDerivedHostsExcept(ThisClass);

        fixture.LiveDerivedHosts(ThisClass).Should().BeGreaterThan(0);
        host.Services.GetRequiredService<IServiceProvider>().Should().NotBeNull();
    }

    [Fact]
    public void A_host_built_for_the_whole_run_survives_a_release()
    {
        var host = fixture.WithRunScopedHost(_ => { });
        _ = host.Services;

        fixture.ReleaseDerivedHostsExcept(AnotherClass);

        host.Services.GetRequiredService<IServiceProvider>().Should().NotBeNull();
    }

    [Fact]
    public void Asking_for_a_run_scoped_host_leaves_the_callers_own_host_alive()
    {
        var own = fixture.WithSetting("Release:Probe", "four");
        _ = own.Services;

        var shared = fixture.WithRunScopedHost(_ => { });
        _ = shared.Services;

        fixture.LiveDerivedHosts(ThisClass).Should().BeGreaterThan(0);
        own.Services.GetRequiredService<IServiceProvider>().Should().NotBeNull(
            "the class still uses the host it derived before it asked for the shared one");
    }

    [Fact]
    public void Restoring_a_resolver_captured_from_a_host_since_disposed_lands_on_a_live_host()
    {
        var host = fixture.WithSetting("Release:Probe", "five");
        var hostResolver = host.Services.GetRequiredService<FastEndpoints.IServiceResolver>();
        FastEndpointsResolver.Current().Should().BeSameAs(hostResolver,
            "the resolver Keep captures must be the derived host's, or this test proves nothing about restoring it");
        var keep = FastEndpointsResolver.Keep();

        fixture.ReleaseDerivedHostsExcept(AnotherClass);
        var written = new List<FastEndpoints.IServiceResolver?>();
        FastEndpointsResolver.OnWrite = written.Add;
        try
        {
            keep.Dispose();
        }
        finally
        {
            FastEndpointsResolver.OnWrite = null;
        }

        // The end state alone cannot tell: writing the disposed resolver back and then repairing
        // lands on a live host too, but leaves a window where another thread reads a dead one.
        written.Should().NotContain(r => ReferenceEquals(r, hostResolver),
            "Restore must not put the static back on the disposed host, even for a moment");
        FastEndpointsResolver.Current().Should().NotBeSameAs(hostResolver);
        FastEndpointsResolver.IsUsable().Should().BeTrue();
    }

    [Fact]
    public void FastEndpoints_resolver_is_left_on_a_live_host_after_the_host_it_named_is_disposed()
    {
        var host = fixture.WithSetting("Release:Probe", "three");
        _ = host.Services;
        FastEndpointsResolver.IsUsable().Should().BeTrue("the host just started owns the resolver");

        fixture.ReleaseDerivedHostsExcept(AnotherClass);

        FastEndpointsResolver.IsUsable().Should().BeTrue(
            "a resolver left on the disposed host fails every lookup made outside a request");
    }

    /// <summary>
    /// A logger a test puts on the static <c>Log.Logger</c>. It notes what it is given, and when
    /// the static logger is closed (which disposes its sinks).
    /// </summary>
    private sealed class StaticLoggerProbe : ILogEventSink, IDisposable
    {
        private readonly ConcurrentQueue<string> _messages = new();
        private readonly TaskCompletionSource _shutdownLogged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyCollection<string> Messages => _messages;

        /// <summary>Program's last act before it would close the logger.</summary>
        public Task ShutdownLogged => _shutdownLogged.Task;

        public bool Closed => _closed.Task.IsCompleted;

        public void Emit(LogEvent logEvent)
        {
            var message = logEvent.RenderMessage();
            _messages.Enqueue(message);
            if (message.Contains("Host Shutting Down", StringComparison.Ordinal))
            {
                _shutdownLogged.TrySetResult();
            }
        }

        public void Dispose() => _closed.TrySetResult();
    }

    private sealed record Lifetime(
        Serilog.ILogger Installed, StaticLoggerProbe Probe, Serilog.ILogger WhileRunning, Serilog.ILogger After);

    /// <summary>
    /// Puts a probe on the static logger, starts a host, disposes it, and waits for the entry point
    /// to finish, which it does on its own thread after the host stops. Reports which logger was
    /// the static one while the host ran and after it was gone, then writes one more event.
    /// </summary>
    private async Task<Lifetime> RunHostUnderProbeAsync(string probeValue)
    {
        var ct = TestContext.Current.CancellationToken;
        var probe = new StaticLoggerProbe();
        var installed = new LoggerConfiguration().WriteTo.Sink(probe).CreateLogger();
        var previous = Log.Logger;
        Log.Logger = installed;
        try
        {
            var host = fixture.WithSetting("Release:Probe", probeValue);
            _ = host.Services;
            var whileRunning = Log.Logger;

            fixture.ReleaseDerivedHostsExcept(AnotherClass);

            // Program writes one last line to the static logger, and closes it right after when it
            // may. A host that took the logger over writes that line somewhere else, so it is not
            // waited for.
            //
            // What this wait can prove: some entry point on this process wrote its last line to the
            // probe, and 500 ms later nothing had closed or replaced the probe. What it cannot: that
            // the line came from the host started here. The line carries nothing that names a host,
            // and the entry point's task is not reachable from the test, so another derived host
            // ending at the same time would satisfy it. The close check is still sound, because
            // nothing in this process closes the static logger while Program leaves it alone.
            if (ReferenceEquals(whileRunning, installed))
            {
                await Task.WhenAny(probe.ShutdownLogged, Task.Delay(TimeSpan.FromSeconds(30), ct));
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
            }

            var after = Log.Logger;
            Log.Information("written after the host was disposed");
            return new Lifetime(installed, probe, whileRunning, after);
        }
        finally
        {
            Log.Logger = previous;
        }
    }

    [Fact]
    public async Task The_static_logger_is_the_same_object_before_a_host_starts_while_it_runs_and_after_it_is_disposed()
    {
        var run = await RunHostUnderProbeAsync("logger-same");

        run.WhileRunning.Should().BeSameAs(run.Installed, "a host built by a test must not replace the static logger");
        run.After.Should().BeSameAs(run.Installed, "disposing a host must not replace or close it");
        run.Probe.ShutdownLogged.IsCompleted.Should().BeTrue(
            "Program writes its last line to the static logger, so the entry point had finished by now");
    }

    [Fact]
    public async Task A_sink_on_the_static_logger_still_receives_events_after_a_host_is_disposed()
    {
        var run = await RunHostUnderProbeAsync("logger-sink");

        run.Probe.Closed.Should().BeFalse("closing the static logger disposes its sinks");
        run.Probe.Messages.Should().Contain("written after the host was disposed");
    }
}
