using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using BarakoCMS.Testing.Fixture;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// For each seam, a real double registered as the real service is never reached from a scratch scope, where the
/// capture sees the call, and is reached from a real tenant's scope exactly as it is without the swap, where the
/// capture sees nothing.
/// </summary>
/// <remarks>
/// The services here are the ones the swap works on: a scoped tenant context, the seam registered as a module or
/// core registers it, then <c>OutboundCaptureSwap.Add</c>, which runs last in <c>AddBarakoCMS</c>.
/// </remarks>
public class OutboundCaptureSwapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider Build(Action<IServiceCollection> seams, bool validateScopes = true)
    {
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        seams(services);
        OutboundCaptureSwap.Add(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validateScopes });
    }

    private static string Scratch => ScratchTenants.NewSlug();

    private static ComposedRequest Composed(string url = "https://erp.example.com/notify") =>
        new("POST", url, new Dictionary<string, string> { ["X-Run"] = "r1" }, "{\"id\":\"inv1\"}", "application/json");

    private static Connector Erp => new() { Slug = "erp", BaseUrl = "https://erp.example.com" };

    private sealed class CountingSms : ISmsService
    {
        public int Calls;

        public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class CountingSender : IConnectorSender
    {
        public int Calls;

        public Task<ConnectorCallResult> ProbeAsync(Connector connector, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ConnectorCallResult(true, 204, 1, null));
        }

        public Task<ConnectorCallResult> SendAsync(Connector connector, ComposedRequest request, SuccessRule rule, string? successJsonPath, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ConnectorCallResult(true, 201, 1, null));
        }
    }

    private sealed class CountingFetcher : IConnectorFetcher
    {
        public int Calls;

        public Task<ConnectorFetchResult> FetchAsync(Connector? connector, ComposedRequest request, int maxBytes, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ConnectorFetchResult(true, 202, 1, null, "real"));
        }
    }

    private sealed class CountingFiles : IFileStore
    {
        public int Calls;

        public bool CanEraseAll => true;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<StoredFileInfo?>(null);
        }

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<Stream?>(null);
        }

        public Task<FileSaveResult> SaveAsync(FileToStore file, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new FileSaveResult { Refused = "real" });
        }

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new FileEraseResult(7, []));
        }
    }

    private sealed record Greeting(string Text);

    private sealed class TypedEmail(Greeting greeting) : IEmailService
    {
        public Greeting Greeting { get; } = greeting;

        public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DisposableSms(List<int> disposals) : ISmsService, IDisposable
    {
        public Task SendSmsAsync(string to, string message, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() => disposals.Add(1);
    }

    [Fact]
    public async Task A_scratch_scope_never_reaches_the_real_email_service_and_the_capture_sees_the_send()
    {
        var real = new RecordingEmailProvider();
        await using var provider = Build(s => s.AddScoped<IEmailService>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);

        await scope.ServiceProvider.GetRequiredService<IEmailService>().SendForTenantAsync("acme", "a@example.com", "Hello", "Body 120", Ct);

        real.Sent.Should().BeEmpty();
        var capture = scope.ServiceProvider.GetRequiredService<IOutboundCapture>();
        capture.Active.Should().BeTrue();
        var item = capture.Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be("email");
        item.Fields["to"].Should().Be("a@example.com");
        item.Fields["subject"].Should().Be("Hello");
        item.Fields["body"].Should().Be("Body 120");
        item.Fields["tenant"].Should().Be("acme");
    }

    [Fact]
    public async Task Every_send_overload_of_the_email_service_is_captured_and_attachments_keep_their_name_and_size_only()
    {
        var real = new RecordingEmailProvider();
        await using var provider = Build(s => s.AddScoped<IEmailService>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);
        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var file = new EmailAttachment { FileName = "invoice.pdf", ContentType = "application/pdf", Content = new byte[1234] };

        await email.SendEmailAsync("a@example.com", "one", "b", Ct);
        await email.SendForTenantAsync("acme", "a@example.com", "two", "b", Ct);
        await email.SendEmailAsync("a@example.com", "three", "b", [file], Ct);
        await email.SendForTenantAsync("acme", "a@example.com", "four", "b", [file], Ct);

        real.Sent.Should().BeEmpty();
        var items = scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items;
        items.Should().HaveCount(4);
        items.Select(i => i.Fields["subject"]).Should().Equal("one", "two", "three", "four");
        items.Select(i => i.Fields["tenant"]).Should().Equal(new string?[] { null, "acme", null, "acme" });
        items[0].Fields["attachments"].Should().BeNull();
        items[2].Fields["attachments"].Should().Be("invoice.pdf (1234 bytes)");
        items.SelectMany(i => i.Fields.Keys).Distinct().Should().BeEquivalentTo(new[] { "tenant", "to", "subject", "body", "attachments" }, "the bytes of a file are never a field");
    }

    [Fact]
    public async Task A_real_tenants_scope_reaches_the_real_email_service_as_before_and_the_capture_records_nothing()
    {
        var real = new RecordingEmailProvider();
        await using var provider = Build(s => s.AddScoped<IEmailService>(_ => real));
        using var scope = provider.CreateScopeForTenant("acme");

        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
        await email.SendForTenantAsync("acme", "a@example.com", "Hello", "Body", Ct);

        email.Should().BeSameAs(real);
        real.Sent.Should().ContainSingle().Which.Subject.Should().Be("Hello");
        var capture = scope.ServiceProvider.GetRequiredService<IOutboundCapture>();
        capture.Active.Should().BeFalse();
        capture.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scratch_scope_never_reaches_the_real_sms_service_and_the_capture_sees_the_send()
    {
        var real = new CountingSms();
        await using var provider = Build(s => s.AddScoped<ISmsService>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);

        await scope.ServiceProvider.GetRequiredService<ISmsService>().SendSmsAsync("+15550100", "Your order shipped", Ct);

        real.Calls.Should().Be(0);
        var item = scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle().Subject;
        item.Kind.Should().Be("sms");
        item.Fields["to"].Should().Be("+15550100");
        item.Fields["message"].Should().Be("Your order shipped");
    }

    [Fact]
    public async Task A_real_tenants_scope_reaches_the_real_sms_service_as_before_and_the_capture_records_nothing()
    {
        var real = new CountingSms();
        await using var provider = Build(s => s.AddScoped<ISmsService>(_ => real));
        using var scope = provider.CreateScopeForTenant("acme");

        var sms = scope.ServiceProvider.GetRequiredService<ISmsService>();
        await sms.SendSmsAsync("+15550100", "Hi", Ct);

        sms.Should().BeSameAs(real);
        real.Calls.Should().Be(1);
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scratch_scope_never_reaches_the_real_connector_sender_and_the_capture_sees_the_request()
    {
        var real = new CountingSender();
        await using var provider = Build(s => s.AddScoped<IConnectorSender>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);
        var sender = scope.ServiceProvider.GetRequiredService<IConnectorSender>();

        var result = await sender.SendAsync(Erp, Composed(), SuccessRule.TwoHundredRange, null, Ct);
        var probe = await sender.ProbeAsync(Erp, Ct);

        real.Calls.Should().Be(0);
        result.Succeeded.Should().BeTrue();
        result.StatusCode.Should().Be(200, "the answer of a request nobody gave one for is 200 with an empty body");
        probe.StatusCode.Should().Be(200);
        var items = scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items;
        items.Should().HaveCount(2);
        items[0].Kind.Should().Be("request");
        items[0].Fields["connector"].Should().Be("erp");
        items[0].Fields["method"].Should().Be("POST");
        items[0].Fields["url"].Should().Be("https://erp.example.com/notify");
        items[0].Fields["body"].Should().Be("{\"id\":\"inv1\"}");
        items[1].Fields["probe"].Should().Be("true");
    }

    [Fact]
    public async Task A_real_tenants_scope_reaches_the_real_connector_sender_as_before_and_the_capture_records_nothing()
    {
        var real = new CountingSender();
        await using var provider = Build(s => s.AddScoped<IConnectorSender>(_ => real));
        using var scope = provider.CreateScopeForTenant("acme");

        var sender = scope.ServiceProvider.GetRequiredService<IConnectorSender>();
        var result = await sender.SendAsync(Erp, Composed(), SuccessRule.TwoHundredRange, null, Ct);

        sender.Should().BeSameAs(real);
        result.StatusCode.Should().Be(201);
        real.Calls.Should().Be(1);
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scratch_scope_never_reaches_the_real_connector_fetcher_and_the_capture_sees_the_fetch()
    {
        var real = new CountingFetcher();
        await using var provider = Build(s => s.AddScoped<IConnectorFetcher>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);

        var result = await scope.ServiceProvider.GetRequiredService<IConnectorFetcher>().FetchAsync(Erp, Composed(), 1024, Ct);

        real.Calls.Should().Be(0);
        result.Succeeded.Should().BeTrue();
        result.Body.Should().BeEmpty();
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle().Which.Kind.Should().Be("fetch");
    }

    [Fact]
    public async Task A_real_tenants_scope_reaches_the_real_connector_fetcher_as_before_and_the_capture_records_nothing()
    {
        var real = new CountingFetcher();
        await using var provider = Build(s => s.AddScoped<IConnectorFetcher>(_ => real));
        using var scope = provider.CreateScopeForTenant("acme");

        var result = await scope.ServiceProvider.GetRequiredService<IConnectorFetcher>().FetchAsync(Erp, Composed(), 1024, Ct);

        result.Body.Should().Be("real");
        real.Calls.Should().Be(1);
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task A_scratch_scope_never_reaches_the_real_file_store_and_a_read_or_a_write_is_refused()
    {
        var real = new CountingFiles();
        await using var provider = Build(s => s.AddScoped<IFileStore>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);
        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();

        var read = () => files.FindPublicAsync(Guid.NewGuid(), Ct);
        var open = () => files.OpenPublicAsync(Guid.NewGuid(), Ct);
        var write = () => files.SaveAsync(new FileToStore { Content = new MemoryStream(new byte[10]), FileName = "a.txt", ContentType = "text/plain" }, Ct);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("Files are not available in a test run.");
        await open.Should().ThrowAsync<InvalidOperationException>();
        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("Files are not available in a test run.");

        real.Calls.Should().Be(0);
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle().Which.Kind.Should().Be("file");
    }

    [Fact]
    public async Task A_real_tenants_scope_reaches_the_real_file_store_as_before_and_the_capture_records_nothing()
    {
        var real = new CountingFiles();
        await using var provider = Build(s => s.AddScoped<IFileStore>(_ => real));
        using var scope = provider.CreateScopeForTenant("acme");

        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();
        await files.FindPublicAsync(Guid.NewGuid(), Ct);
        var saved = await files.SaveAsync(new FileToStore { Content = new MemoryStream(), FileName = "a.txt", ContentType = "text/plain" }, Ct);

        files.Should().BeSameAs(real);
        saved.Refused.Should().Be("real");
        real.Calls.Should().Be(2);
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task The_file_store_of_a_scratch_scope_can_erase_a_tenant_and_finds_no_file_so_the_clean_up_can_finish()
    {
        var real = new CountingFiles();
        await using var provider = Build(s => s.AddScoped<IFileStore>(_ => real));
        using var scope = provider.CreateScopeForTenant(Scratch);
        var files = scope.ServiceProvider.GetRequiredService<IFileStore>();

        var erased = await files.EraseAllAsync(500, [], Ct);

        files.CanEraseAll.Should().BeTrue();
        erased.Removed.Should().Be(0, "the real store answers 7 removed, so the call was not its");
        erased.Failed.Should().BeEmpty();
        real.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_registration_by_type_is_built_by_the_container_for_a_real_tenant_with_its_own_dependencies()
    {
        await using var provider = Build(s =>
        {
            s.AddSingleton(new Greeting("hello"));
            s.AddScoped<IEmailService, TypedEmail>();
        });
        using var scope = provider.CreateScopeForTenant("acme");

        scope.ServiceProvider.GetRequiredService<IEmailService>().Should().BeOfType<TypedEmail>()
            .Which.Greeting.Text.Should().Be("hello");
    }

    [Fact]
    public async Task A_scoped_seam_stays_scoped_one_instance_for_a_scope_and_a_new_one_for_the_next()
    {
        await using var provider = Build(s =>
        {
            s.AddSingleton(new Greeting("x"));
            s.AddScoped<IEmailService, TypedEmail>();
        });

        using var first = provider.CreateScopeForTenant("acme");
        using var second = provider.CreateScopeForTenant("acme");

        var one = first.ServiceProvider.GetRequiredService<IEmailService>();
        one.Should().BeSameAs(first.ServiceProvider.GetRequiredService<IEmailService>());
        one.Should().NotBeSameAs(second.ServiceProvider.GetRequiredService<IEmailService>());

        var root = () => provider.GetRequiredService<IEmailService>();
        root.Should().Throw<InvalidOperationException>("a scoped seam still cannot be asked of the root provider, as before the swap");
    }

    [Fact]
    public async Task A_real_service_is_disposed_with_the_scope_that_made_it()
    {
        var disposals = new List<int>();
        await using var provider = Build(s => s.AddScoped<ISmsService>(_ => new DisposableSms(disposals)));

        using (var scope = provider.CreateScopeForTenant("acme"))
        {
            scope.ServiceProvider.GetRequiredService<ISmsService>();
        }

        disposals.Should().NotBeEmpty("the scope disposes what it created");
    }

    [Fact]
    public async Task A_singleton_seam_is_left_as_it_is_and_a_scratch_scope_gets_it()
    {
        var real = new CountingSms();
        await using var provider = Build(s => s.AddSingleton<ISmsService>(real));
        using var scope = provider.CreateScopeForTenant(Scratch);

        scope.ServiceProvider.GetRequiredService<ISmsService>().Should().BeSameAs(real, "a singleton cannot see the scope, so the swap leaves it and the check names it");
        provider.GetRequiredService<ISmsService>().Should().BeSameAs(real);
    }

    [Fact]
    public async Task A_registration_made_after_the_swap_wins_and_adding_the_swap_again_wraps_it()
    {
        var module = new CountingSms();
        var host = new CountingSms();
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>();
        services.AddScoped<ISmsService>(_ => module);
        OutboundCaptureSwap.Add(services);
        services.AddScoped<ISmsService>(_ => host);
        var count = services.Count;

        await using (var before = services.BuildServiceProvider())
        {
            using var scope = before.CreateScopeForTenant(Scratch);
            scope.ServiceProvider.GetRequiredService<ISmsService>().Should().BeSameAs(host, "the last registration wins and the swap did not see it");
        }

        OutboundCaptureSwap.Add(services);
        OutboundCaptureSwap.Add(services);

        services.Count.Should().Be(count + 1, "the second call wraps the host's registration once and the third finds it wrapped");
        await using var after = services.BuildServiceProvider();
        using var scratch = after.CreateScopeForTenant(Scratch);
        await scratch.ServiceProvider.GetRequiredService<ISmsService>().SendSmsAsync("+1", "m", Ct);
        host.Calls.Should().Be(0);
        module.Calls.Should().Be(0);
        using var realScope = after.CreateScopeForTenant("acme");
        realScope.ServiceProvider.GetRequiredService<ISmsService>().Should().BeSameAs(host);
    }

    [Fact]
    public async Task A_scope_whose_tenant_cannot_be_read_gets_the_capture_and_never_the_real_service()
    {
        var real = new CountingSms();
        var services = new ServiceCollection();
        services.AddScoped<TenantContext>(_ => throw new InvalidOperationException("no tenant"));
        services.AddScoped<ISmsService>(_ => real);
        OutboundCaptureSwap.Add(services);
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        await scope.ServiceProvider.GetRequiredService<ISmsService>().SendSmsAsync("+1", "m", Ct);

        real.Calls.Should().Be(0);
        var capture = scope.ServiceProvider.GetRequiredService<IOutboundCapture>();
        capture.Active.Should().BeTrue();
        capture.Tenant.Should().Be("unknown");
        capture.Items.Should().ContainSingle();
    }

    [Fact]
    public async Task A_seam_resolved_from_the_root_provider_belongs_to_the_default_tenant_unless_the_root_names_a_scratch_tenant()
    {
        var real = new CountingSms();
        await using var plain = Build(s => s.AddScoped<ISmsService>(_ => real), validateScopes: false);

        plain.GetRequiredService<ISmsService>().Should().BeSameAs(real, "the root's own tenant is the default one, which is not a scratch tenant");

        var services = new ServiceCollection();
        services.AddScoped(_ => new TenantContext { Slug = Scratch });
        services.AddScoped<ISmsService>(_ => real);
        OutboundCaptureSwap.Add(services);
        await using var scratchRoot = services.BuildServiceProvider();

        var rooted = scratchRoot.GetRequiredService<ISmsService>();
        await rooted.SendSmsAsync("+1", "m", Ct);

        rooted.Should().BeAssignableTo<ICapturingSeam>();
        real.Calls.Should().Be(0);
    }

    [Fact]
    public async Task The_capture_of_one_scratch_scope_is_never_the_capture_of_another()
    {
        var real = new CountingSms();
        await using var provider = Build(s => s.AddScoped<ISmsService>(_ => real));
        using var one = provider.CreateScopeForTenant(Scratch);
        using var two = provider.CreateScopeForTenant(Scratch);

        await one.ServiceProvider.GetRequiredService<ISmsService>().SendSmsAsync("+1", "for one", Ct);

        one.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().ContainSingle();
        two.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }
}
