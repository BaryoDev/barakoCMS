using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Workflows.Actions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using BarakoCMS.Testing.Fixture;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Content = barakoCMS.Models.Content;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// The Email and SMS actions fail a step when the host has no provider, which they tell by the service they were handed.
/// In a scratch scope they are handed the capturing service, and a test run has to end as the host would end.
/// </summary>
public class OutboundCaptureActionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class HostSms : ISmsService
    {
        public int Calls;

        public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private static readonly Content Entry = new() { Id = Guid.NewGuid(), ContentType = "article" };

    private static Dictionary<string, string> Mail(string? attachments = null)
    {
        var parameters = new Dictionary<string, string> { ["To"] = "a@example.com", ["Subject"] = "s", ["Body"] = "b" };
        if (attachments is not null)
        {
            parameters["Attachments"] = attachments;
        }

        return parameters;
    }

    private static async Task<(barakoCMS.Features.Workflows.WorkflowActionResult Scratch, barakoCMS.Features.Workflows.WorkflowActionResult Real)> EmailBothAsync(
        ServiceProvider provider, Dictionary<string, string> parameters)
    {
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var real = provider.CreateScopeForTenant("acme");

        var inScratch = await new EmailAction(scratch.ServiceProvider.GetRequiredService<IEmailService>(), NullLogger<EmailAction>.Instance)
            .RunAsync(parameters, Entry, Ct);
        var inReal = await new EmailAction(real.ServiceProvider.GetRequiredService<IEmailService>(), NullLogger<EmailAction>.Instance)
            .RunAsync(parameters, Entry, Ct);
        return (inScratch, inReal);
    }

    [Fact]
    public async Task On_a_host_with_core_s_default_email_a_step_fails_in_a_test_run_as_it_does_in_production()
    {
        await using var provider = OutboundCaptureCheckTests.Boot().BuildServiceProvider();

        var (scratch, real) = await EmailBothAsync(provider, Mail());

        real.Succeeded.Should().BeFalse();
        scratch.Succeeded.Should().BeFalse();
        scratch.Retryable.Should().Be(real.Retryable);
        scratch.Error.Should().Be(real.Error).And.Contain("No email provider is configured");
    }

    [Fact]
    public async Task On_a_host_with_core_s_default_email_a_step_with_attachments_fails_the_same_way_before_any_file_is_read()
    {
        await using var provider = OutboundCaptureCheckTests.Boot().BuildServiceProvider();

        var (scratch, real) = await EmailBothAsync(provider, Mail("{{data.Doc}}"));

        scratch.Succeeded.Should().BeFalse();
        scratch.Error.Should().Be(real.Error).And.Contain("No email provider is configured");
    }

    [Fact]
    public async Task On_a_host_with_a_real_email_provider_a_step_succeeds_in_a_test_run_and_sends_nothing()
    {
        var mail = new RecordingEmailProvider();
        await using var provider = OutboundCaptureCheckTests.Boot(module: s => s.AddScoped<IEmailService>(_ => mail)).BuildServiceProvider();

        var (scratch, real) = await EmailBothAsync(provider, Mail());

        scratch.Succeeded.Should().BeTrue();
        real.Succeeded.Should().BeTrue();
        mail.Sent.Should().ContainSingle("only the real tenant's scope reached the provider");
    }

    [Fact]
    public async Task On_a_host_with_core_s_default_sms_a_step_fails_in_a_test_run_as_it_does_in_production()
    {
        await using var provider = OutboundCaptureCheckTests.Boot().BuildServiceProvider();
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var real = provider.CreateScopeForTenant("acme");
        var parameters = new Dictionary<string, string> { ["To"] = "+15550100", ["Message"] = "hi" };

        var inScratch = await new SmsAction(scratch.ServiceProvider.GetRequiredService<ISmsService>(), NullLogger<SmsAction>.Instance)
            .RunAsync(parameters, Entry, Ct);
        var inReal = await new SmsAction(real.ServiceProvider.GetRequiredService<ISmsService>(), NullLogger<SmsAction>.Instance)
            .RunAsync(parameters, Entry, Ct);

        inReal.Succeeded.Should().BeFalse();
        inScratch.Succeeded.Should().BeFalse();
        inScratch.Error.Should().Be(inReal.Error).And.Contain("No SMS provider is configured");
    }

    [Fact]
    public async Task On_a_host_with_a_real_sms_provider_a_step_succeeds_in_a_test_run_and_sends_nothing()
    {
        var sms = new HostSms();
        await using var provider = OutboundCaptureCheckTests.Boot(module: s => s.AddScoped<ISmsService>(_ => sms)).BuildServiceProvider();
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());

        var result = await new SmsAction(scratch.ServiceProvider.GetRequiredService<ISmsService>(), NullLogger<SmsAction>.Instance)
            .RunAsync(new() { ["To"] = "+15550100", ["Message"] = "hi" }, Entry, Ct);

        result.Succeeded.Should().BeTrue();
        sms.Calls.Should().Be(0);
        scratch.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle().Which.Kind.Should().Be("sms");
    }

    [Fact]
    public async Task A_capturing_service_stands_in_for_the_default_only_when_it_replaced_the_default()
    {
        var mail = new RecordingEmailProvider();
        await using var withProvider = OutboundCaptureCheckTests.Boot(module: s => s.AddScoped<IEmailService>(_ => mail)).BuildServiceProvider();
        await using var withDefault = OutboundCaptureCheckTests.Boot().BuildServiceProvider();

        using var a = withProvider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var b = withDefault.CreateScopeForTenant(ScratchTenants.NewSlug());

        barakoCMS.Infrastructure.Capture.IStandsInForDefault standIn(IServiceScope s) =>
            (barakoCMS.Infrastructure.Capture.IStandsInForDefault)s.ServiceProvider.GetRequiredService<IEmailService>();
        standIn(a).StandsInForDefault.Should().BeFalse();
        standIn(b).StandsInForDefault.Should().BeTrue();
    }

    private sealed class SubclassedMockMail(Microsoft.Extensions.Logging.ILogger<MockEmailService> logger) : MockEmailService(logger)
    {
    }

    private sealed class SubclassedMockSms(Microsoft.Extensions.Logging.ILogger<MockSmsService> logger) : MockSmsService(logger)
    {
    }

    [Fact]
    public async Task A_provider_that_subclasses_the_core_mock_is_read_as_a_mock_in_a_scratch_scope_as_the_actions_read_it_on_a_real_tenant()
    {
        await using var provider = OutboundCaptureCheckTests.Boot(module: s =>
        {
            s.AddScoped<IEmailService, SubclassedMockMail>();
            s.AddScoped<ISmsService, SubclassedMockSms>();
        }).BuildServiceProvider();
        using var scratch = provider.CreateScopeForTenant(ScratchTenants.NewSlug());
        using var real = provider.CreateScopeForTenant("acme");

        real.ServiceProvider.GetRequiredService<IEmailService>().Should().BeAssignableTo<MockEmailService>();
        ((barakoCMS.Infrastructure.Capture.IStandsInForDefault)scratch.ServiceProvider.GetRequiredService<IEmailService>())
            .StandsInForDefault.Should().BeTrue();
        ((barakoCMS.Infrastructure.Capture.IStandsInForDefault)scratch.ServiceProvider.GetRequiredService<ISmsService>())
            .StandsInForDefault.Should().BeTrue();
    }
}
