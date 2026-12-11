using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Capture;
using barakoCMS.Infrastructure.Erasure;
using barakoCMS.Infrastructure.Multitenancy;
using BarakoCMS.Testing.Fixture;
using BarakoCMS.Tests.Features.Tenants;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BarakoCMS.Tests.Features.Capture;

/// <summary>
/// A scratch run on a host whose real file store and real email provider are doubles: the run's scope never reaches
/// them, its clean up finishes without the real file store, and a real tenant's scope on the same host reaches them
/// as it did.
/// </summary>
/// <remarks>
/// The doubles are registered after the host's own, so the swap is added again over them, as <c>AddBarakoCMS</c> does
/// over a module's. The class writes ledger rows and rows under scratch slugs, so it is on the serial list.
/// </remarks>
[Collection("IntegrationSerial")]
public class ScratchRunSendersTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];
    private readonly List<WebApplicationFactory<Program>> _hosts = [];

    public ScratchRunSendersTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _hosts.ForEach(h => h.Dispose());
        await ScratchSeed.ForgetAsync(Store, _slugs);
    }

    private sealed class RealFiles(bool canErase) : IFileStore
    {
        public int Calls;

        public bool CanEraseAll => canErase;

        public Task<StoredFileInfo?> FindPublicAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<StoredFileInfo?>(null);
        }

        public Task<Stream?> OpenPublicAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult<Stream?>(null);
        }

        public Task<FileEraseResult> EraseAllAsync(int batchSize, IReadOnlyCollection<Guid> skip, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new FileEraseResult(0, []));
        }
    }

    /// <summary>A host derived from the fixture's, with what <paramref name="register"/> adds after the host's own.</summary>
    private WebApplicationFactory<Program> Derived(Action<IServiceCollection> register)
    {
        var host = _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            register(services);
        }));
        _hosts.Add(host);
        return host;
    }

    private WebApplicationFactory<Program> HostWith(RealFiles files, RecordingEmailProvider mail) =>
        Derived(services =>
        {
            services.AddScoped<IFileStore>(_ => files);
            services.AddScoped<IEmailService>(_ => mail);
            OutboundCaptureSwap.Add(services);
        });

    private ScratchTenantRun RunOf(WebApplicationFactory<Program> host) =>
        new(Store, host.Services, ActivatorUtilities.CreateInstance<ScratchCleaner>(host.Services),
            new ScratchOptions(4, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5),
            new ErasureOptions(), TimeProvider.System, NullLogger<ScratchTenantRun>.Instance, null);

    private static string RealHandle() => $"real-{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task A_run_cleans_up_without_calling_the_real_file_store_and_its_scope_reaches_neither_it_nor_the_real_email_provider()
    {
        var files = new RealFiles(canErase: true);
        var mail = new RecordingEmailProvider();
        var host = HostWith(files, mail);
        var run = RunOf(host);
        var refused = "";
        var found = true;
        var captured = 0;

        var result = await run.RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            await ScratchSeed.WriteAsync(Store, scope.Slug, 1, ct);
            var store = scope.Services.GetRequiredService<IFileStore>();
            found = await store.FindPublicAsync(Guid.NewGuid(), ct) is not null;
            var file = new FileToStore { Content = new MemoryStream(new byte[3]), FileName = "a.txt", ContentType = "text/plain" };
            refused = (await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(file, ct))).Message;
            await scope.Services.GetRequiredService<IEmailService>().SendEmailAsync("a@example.com", "Hello", "Body", ct);
            captured = scope.Services.GetRequiredService<IOutboundCapture>().Items.Count;
            return scope.Slug;
        }, Ct);

        result.Cleaned.Should().BeTrue("every row is gone and the ledger row with them");
        (await ScratchSeed.LedgerRowsAsync(Store, result.Value!, Ct)).Should().BeEmpty();
        (await ScratchSeed.TotalAsync(host.Services, Store, result.Value!, Ct)).Should().Be(0);
        files.Calls.Should().Be(0, "neither the run nor its clean up asked the real file store anything");
        mail.Sent.Should().BeEmpty();
        found.Should().BeFalse("a scratch tenant holds no files");
        refused.Should().Be("Files are not available in a test run.");
        captured.Should().Be(2, "the refused write and the email are both items");
    }

    [Fact]
    public async Task A_clean_up_finishes_on_a_host_whose_real_file_store_cannot_erase_and_does_not_call_it()
    {
        var files = new RealFiles(canErase: false);
        var host = HostWith(files, new RecordingEmailProvider());
        var slug = ScratchTenants.NewSlug();
        _slugs.Add(slug);
        await ScratchSeed.WriteAsync(Store, slug, 1, Ct);
        await ScratchSeed.LedgerAsync(Store, slug, RealHandle(), DateTimeOffset.UtcNow.AddHours(1), ScratchRunState.Running, Ct);
        (await ScratchSeed.TotalAsync(host.Services, Store, slug, Ct)).Should().BeGreaterThan(0);

        var result = await ActivatorUtilities.CreateInstance<ScratchCleaner>(host.Services).CleanAsync(slug, Ct);

        result.Kind.Should().Be(ScratchCleanKind.Cleaned, "the file store of a scratch scope is the scratch one, which can erase");
        files.Calls.Should().Be(0);
        (await ScratchSeed.TotalAsync(host.Services, Store, slug, Ct)).Should().Be(0);
    }

    private async Task<int> LedgerRowsFor(string realTenant)
    {
        await using var query = Store.QuerySession();
        return await query.Query<ScratchRun>().CountAsync(r => r.RealTenant == realTenant, Ct);
    }

    [Fact]
    public async Task A_host_with_a_singleton_email_service_has_its_run_refused_and_the_service_is_never_called()
    {
        var host = Derived(services =>
        {
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService, SingletonMail>();
        });
        var real = RealHandle();
        var ran = false;

        var result = await RunOf(host).RunAsync(real, null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.NotCapturing);
        result.Cleaned.Should().BeFalse();
        result.Reason.Should().Contain("IEmailService resolves to SingletonMail");
        ran.Should().BeFalse();
        SingletonMail.Calls.Should().Be(0);
        (await LedgerRowsFor(real)).Should().Be(0, "no ledger row, so no scratch tenant was made");
        host.Services.GetRequiredService<OutboundCaptureRegistry>().Open.Should().Be(0);
    }

    [Fact]
    public async Task A_host_with_an_instance_registered_for_a_seam_has_its_run_refused_and_names_each_seam()
    {
        var mail = new RecordingEmailProvider();
        var files = new RealFiles(canErase: true);
        var host = Derived(services =>
        {
            services.RemoveAll<IEmailService>();
            services.AddSingleton<IEmailService>(mail);
            services.RemoveAll<IFileStore>();
            services.AddSingleton<IFileStore>(files);
        });
        var real = RealHandle();
        var ran = false;

        var result = await RunOf(host).RunAsync(real, null, (_, _) =>
        {
            ran = true;
            return Task.FromResult(1);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.NotCapturing);
        result.Reason.Should().Contain("IEmailService").And.Contain("IFileStore").And.NotContain("ISmsService");
        ran.Should().BeFalse();
        mail.Sent.Should().BeEmpty();
        files.Calls.Should().Be(0);
        (await LedgerRowsFor(real)).Should().Be(0);
    }

    [Fact]
    public async Task A_host_with_the_defaults_runs_as_before_and_the_run_is_not_refused()
    {
        var host = Derived(services =>
        {
            services.RemoveAll<IEmailService>();
            services.AddScoped<IEmailService, barakoCMS.Infrastructure.Services.MockEmailService>();
            OutboundCaptureSwap.Add(services);
        });

        var result = await RunOf(host).RunAsync(RealHandle(), null, (scope, _) =>
        {
            _slugs.Add(scope.Slug);
            return Task.FromResult(scope.Slug);
        }, Ct);

        result.Admission.Should().Be(ScratchAdmission.Admitted);
        result.Cleaned.Should().BeTrue();
    }

    [Fact]
    public async Task The_scopes_of_one_run_share_a_capture_that_is_gone_when_the_run_ends()
    {
        var host = HostWith(new RealFiles(canErase: true), new RecordingEmailProvider());
        var registry = host.Services.GetRequiredService<OutboundCaptureRegistry>();
        var seen = -1;
        var open = -1;

        var result = await RunOf(host).RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            using var attempt = host.Services.CreateScopeForTenant(scope.Slug);
            await attempt.ServiceProvider.GetRequiredService<IEmailService>().SendEmailAsync("a@example.com", "From an attempt", "b", ct);
            seen = scope.Services.GetRequiredService<IOutboundCapture>().Items.Count;
            open = registry.Open;
            return scope.Slug;
        }, Ct);

        seen.Should().Be(1, "the scope of the run reads what a later scope of the same run recorded");
        open.Should().Be(1);
        registry.Open.Should().Be(0);
        registry.Find(result.Value!).Should().BeNull();
    }

    [Fact]
    public async Task The_capture_of_a_run_is_gone_after_the_run_throws_too()
    {
        var host = HostWith(new RealFiles(canErase: true), new RecordingEmailProvider());
        var registry = host.Services.GetRequiredService<OutboundCaptureRegistry>();
        var slug = "";

        var run = () => RunOf(host).RunAsync<int>(RealHandle(), null, (scope, _) =>
        {
            slug = scope.Slug;
            _slugs.Add(slug);
            registry.Find(slug).Should().NotBeNull();
            throw new InvalidOperationException("the case blew up");
        }, Ct);

        await run.Should().ThrowAsync<InvalidOperationException>().WithMessage("the case blew up");
        registry.Open.Should().Be(0);
        registry.Find(slug).Should().BeNull();
        (await ScratchSeed.LedgerRowsAsync(Store, slug, Ct)).Should().BeEmpty("the clean up ran as well");
    }

    private sealed class SingletonMail : IEmailService
    {
        public static int Calls;

        public Task SendEmailAsync(string to, string subject, string body, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_real_tenants_scope_on_the_same_host_reaches_the_real_file_store_and_email_provider()
    {
        var files = new RealFiles(canErase: true);
        var mail = new RecordingEmailProvider();
        var host = HostWith(files, mail);

        using var scope = host.Services.CreateScopeForTenant(RealHandle());
        var store = scope.ServiceProvider.GetRequiredService<IFileStore>();
        await store.FindPublicAsync(Guid.NewGuid(), Ct);
        await scope.ServiceProvider.GetRequiredService<IEmailService>().SendEmailAsync("a@example.com", "Hello", "Body", Ct);

        store.Should().BeSameAs(files);
        files.Calls.Should().Be(1);
        mail.Sent.Should().ContainSingle().Which.Subject.Should().Be("Hello");
        scope.ServiceProvider.GetRequiredService<IOutboundCapture>().Items.Should().BeEmpty();
    }
}
