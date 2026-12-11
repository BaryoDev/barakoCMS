// Aliased: Microsoft.Extensions.DependencyInjection also ships a ServiceCollectionExtensions.
using Host = barakoCMS.Extensions.ServiceCollectionExtensions;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using BarakoCMS.Testing.Fixture;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The seams core registers, and those a module registers before core, are swapped by <c>AddBarakoCMS</c>. A service
/// a host registers after it is not, and the check names it, at start and when it is called again, without throwing.
/// </summary>
public class OutboundCaptureCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class Seams(Action<IServiceCollection> register) : IBarakoModule
    {
        public string Name => "Seams";

        public void ConfigureServices(IServiceCollection services, IConfiguration configuration) => register(services);
    }

    internal static IServiceCollection Boot(Action<IServiceCollection>? module = null, Action<IServiceCollection>? host = null)
    {
        var pairs = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=none",
            ["JWT:Key"] = "test-super-secret-key-that-is-at-least-32-chars-long",
        };
        if (module is not null)
        {
            pairs["BarakoCMS:Modules:Enabled"] = "Seams";
        }

        var services = new ServiceCollection();
        services.AddLogging();
        Host.AddBarakoCMS(services.AsDevelopmentHost(), new ConfigurationBuilder().AddInMemoryCollection(pairs).Build(), m =>
        {
            m.Discover = false;
            if (module is not null)
            {
                m.Add(new Seams(module));
            }
        });
        host?.Invoke(services);
        return services;
    }

    private sealed class HostEmail : IEmailService
    {
        public int Calls;

        public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class HostSms : ISmsService
    {
        public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class HostSender : IConnectorSender, IConnectorDeliverySender
    {
        public Task<ConnectorCallResult> ProbeAsync(Connector connector, CancellationToken ct) => Task.FromResult(new ConnectorCallResult(true, 200, 0, null));

        public Task<ConnectorCallResult> SendAsync(Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath, CancellationToken ct) =>
            Task.FromResult(new ConnectorCallResult(true, 200, 0, null));

        public Task<ConnectorCallResult> SendAsync(
            Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath, ConnectorDeliveryContext delivery, CancellationToken ct) =>
            Task.FromResult(new ConnectorCallResult(true, 200, 0, null));
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task A_host_that_registers_nothing_after_AddBarakoCMS_captures_every_seam_in_a_scratch_scope()
    {
        await using var provider = Boot().BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Should().BeEmpty(report.Describe());
        report.Ok.Should().BeTrue();
        using var scope = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        scope.ServiceProvider.GetRequiredService<IEmailService>().Should().BeOfType<CapturingEmailService>();
        scope.ServiceProvider.GetRequiredService<ISmsService>().Should().BeOfType<CapturingSmsService>();
        scope.ServiceProvider.GetRequiredService<IConnectorSender>().Should().BeOfType<CapturingConnectorSender>();
        scope.ServiceProvider.GetRequiredService<IConnectorFetcher>().Should().BeOfType<CapturingConnectorSender>();
        scope.ServiceProvider.GetRequiredService<IFileStore>().Should().BeOfType<NoFileStore>(
            "a host with no file module keeps core's own store, which every site that tests for it handles");
    }

    [Fact]
    public async Task A_host_with_a_file_module_gets_the_scratch_file_store_in_a_scratch_scope_and_its_own_for_a_real_tenant()
    {
        var services = Boot(module: s => s.AddScoped<IFileStore, HostFiles>());
        await using var provider = services.BuildServiceProvider();

        new OutboundCaptureCheck(provider).Run().Ok.Should().BeTrue();
        using (var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug()))
        {
            scratch.ServiceProvider.GetRequiredService<IFileStore>().Should().BeOfType<ScratchFileStore>();
        }

        using var real = provider.CreateScopeForTenant("acme");
        real.ServiceProvider.GetRequiredService<IFileStore>().Should().BeOfType<HostFiles>();
    }

    [Fact]
    public async Task A_host_whose_tenant_context_cannot_be_resolved_is_reported_and_not_taken_for_safe()
    {
        var services = Boot();
        services.AddScoped<TenantContext>(_ => throw new InvalidOperationException("no tenant"));
        await using var provider = services.BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Ok.Should().BeFalse("a check that could not look is not a check that found nothing");
        report.Uncaptured.Should().ContainSingle().Which.Seam.Should().Be("(all)");
    }

    [Fact]
    public async Task A_real_tenants_scope_gets_core_s_own_default_services_as_before()
    {
        await using var provider = Boot().BuildServiceProvider();
        using var scope = provider.CreateScopeForTenant("acme");

        scope.ServiceProvider.GetRequiredService<IEmailService>().Should().BeOfType<MockEmailService>();
        scope.ServiceProvider.GetRequiredService<ISmsService>().Should().BeOfType<MockSmsService>();
        scope.ServiceProvider.GetRequiredService<IFileStore>().Should().BeOfType<NoFileStore>();
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Active.Should().BeFalse();
    }

    [Fact]
    public async Task A_module_that_registers_the_seams_before_core_is_swapped_and_its_instances_stay_for_a_real_tenant()
    {
        var mail = new RecordingEmailProvider();
        var sms = new HostSms();
        var services = Boot(module: s =>
        {
            s.AddScoped<IEmailService>(_ => mail);
            s.AddScoped<ISmsService>(_ => sms);
        });
        await using var provider = services.BuildServiceProvider();

        using (var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug()))
        {
            await scratch.ServiceProvider.GetRequiredService<IEmailService>().SendEmailAsync("a@example.com", "s", "b", Ct);
            mail.Sent.Should().BeEmpty();
            scratch.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle();
        }

        using var real = provider.CreateScopeForTenant("acme");
        real.ServiceProvider.GetRequiredService<IEmailService>().Should().BeSameAs(mail);
        real.ServiceProvider.GetRequiredService<ISmsService>().Should().BeSameAs(sms);
        new OutboundCaptureCheck(provider).Run().Ok.Should().BeTrue();
    }

    [Fact]
    public async Task A_service_registered_after_AddBarakoCMS_is_not_swapped_and_the_check_names_it_and_only_it()
    {
        var host = new HostEmail();
        await using var provider = Boot(host: s => s.AddScoped<IEmailService>(_ => host)).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Ok.Should().BeFalse();
        report.Uncaptured.Should().ContainSingle().Which.Should().Be(new UncapturedSeam("IEmailService", "HostEmail"));
        report.Describe().Should().Contain("IEmailService resolves to HostEmail").And.NotContain("ISmsService");
    }

    [Fact]
    public async Task Every_seam_a_host_replaces_is_named_a_singleton_one_included_and_a_sender_that_also_records_deliveries_is_named_twice()
    {
        await using var provider = Boot(host: s =>
        {
            s.AddSingleton<ISmsService>(new HostSms());
            s.AddScoped<IConnectorSender, HostSender>();
            s.AddScoped<IFileStore, HostFiles>();
        }).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        report.Uncaptured.Select(u => u.Seam).Should().BeEquivalentTo(
            new[] { "ISmsService", "IConnectorSender", "IConnectorDeliverySender", "IFileStore" });
    }

    [Fact]
    public async Task A_seam_that_cannot_be_resolved_is_named_with_the_reason_and_the_check_still_answers()
    {
        await using var provider = Boot(host: s => s.AddScoped<ISmsService>(_ => throw new InvalidOperationException("no key"))).BuildServiceProvider();

        var report = new OutboundCaptureCheck(provider).Run();

        var named = report.Uncaptured.Should().ContainSingle().Subject;
        named.Seam.Should().Be("ISmsService");
        named.Found.Should().Contain("could not be resolved").And.Contain("InvalidOperationException");
    }

    [Fact]
    public void A_host_that_cannot_make_a_scratch_scope_is_reported_and_the_check_does_not_throw()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var check = new OutboundCaptureCheck(provider);

        var report = check.Run();

        report.Ok.Should().BeFalse();
        report.Uncaptured.Should().ContainSingle().Which.Seam.Should().Be("(all)");
        check.Last.Should().BeSameAs(report);
    }

    [Fact]
    public async Task The_check_can_be_run_again_after_a_registration_is_added_and_keeps_the_last_result()
    {
        var services = Boot();
        await using var before = services.BuildServiceProvider();
        var check = new OutboundCaptureCheck(before);
        check.Last.Should().BeNull();
        check.Run().Ok.Should().BeTrue();

        services.AddScoped<ISmsService, HostSms>();
        await using var after = services.BuildServiceProvider();
        var again = new OutboundCaptureCheck(after);

        again.Run().Ok.Should().BeFalse();
        again.Last!.Uncaptured.Should().ContainSingle().Which.Seam.Should().Be("ISmsService");
        check.Last!.Ok.Should().BeTrue("another check keeps its own last result");
    }

    [Fact]
    public async Task The_start_up_service_logs_a_warning_naming_the_seam_and_does_not_throw()
    {
        await using var provider = Boot(host: s => s.AddScoped<IEmailService, HostEmail>()).BuildServiceProvider();
        var log = new ListLogger<OutboundCaptureCheckService>();
        var check = new OutboundCaptureCheck(provider);

        await new OutboundCaptureCheckService(check, log).StartAsync(Ct);

        log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Warning).Which.Message.Should().Contain("IEmailService resolves to HostEmail");
        check.Last.Should().NotBeNull();
    }

    [Fact]
    public async Task The_start_up_service_logs_no_warning_when_every_seam_captures()
    {
        await using var provider = Boot().BuildServiceProvider();
        var log = new ListLogger<OutboundCaptureCheckService>();

        await new OutboundCaptureCheckService(new OutboundCaptureCheck(provider), log).StartAsync(Ct);

        log.Lines.Should().NotContain(l => l.Level >= LogLevel.Warning);
    }

    [Fact]
    public void AddBarakoCMS_registers_the_check_and_its_start_up_service_and_the_capture_once()
    {
        var services = Boot();

        services.Where(d => !d.IsKeyedService && d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(OutboundCaptureCheckService)).Should().ContainSingle();
        services.Where(d => d.ServiceType == typeof(OutboundCaptureCheck)).Should().ContainSingle();
        services.Where(d => d.ServiceType == typeof(IOutboundCapture)).Should().ContainSingle();
    }

    [Fact]
    public void What_core_registered_for_each_seam_is_still_readable_through_the_swap()
    {
        var services = Boot();

        OutboundCaptureSwap.Registered(services, typeof(IFileStore)).Should().ContainSingle().Which.ImplementationType.Should().Be<NoFileStore>();
        OutboundCaptureSwap.Registered(services, typeof(IEmailService)).Should().ContainSingle().Which.ImplementationType.Should().Be<MockEmailService>();
        OutboundCaptureSwap.Registered(services, typeof(ISmsService)).Should().ContainSingle().Which.ImplementationType.Should().Be<MockSmsService>();
    }

    private sealed class HostFiles : IFileStore
    {
        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<StoredFileInfo?>(null);

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
    }
}
