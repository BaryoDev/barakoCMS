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
    private WebApplicationFactory<Program>? _host;

    public ScratchRunSendersTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _host?.Dispose();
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

    private WebApplicationFactory<Program> HostWith(RealFiles files, RecordingEmailProvider mail) =>
        _host ??= _fixture.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            ScratchSeed.WithoutJanitor(services);
            services.AddScoped<IFileStore>(_ => files);
            services.AddScoped<IEmailService>(_ => mail);
            OutboundCaptureSwap.Add(services);
        }));

    private static string RealHandle() => $"real-{Guid.NewGuid():N}"[..16];

    [Fact]
    public async Task A_run_cleans_up_without_calling_the_real_file_store_and_its_scope_reaches_neither_it_nor_the_real_email_provider()
    {
        var files = new RealFiles(canErase: true);
        var mail = new RecordingEmailProvider();
        var host = HostWith(files, mail);
        var cleaner = ActivatorUtilities.CreateInstance<ScratchCleaner>(host.Services);
        var run = new ScratchTenantRun(
            Store, host.Services, cleaner, new ScratchOptions(4, TimeSpan.FromSeconds(60), TimeSpan.FromHours(1), 5),
            new ErasureOptions(), TimeProvider.System, NullLogger<ScratchTenantRun>.Instance, null);
        var refused = "";
        var captured = 0;

        var result = await run.RunAsync(RealHandle(), null, async (scope, ct) =>
        {
            _slugs.Add(scope.Slug);
            await ScratchSeed.WriteAsync(Store, scope.Slug, 1, ct);
            var store = scope.Services.GetRequiredService<IFileStore>();
            refused = (await Assert.ThrowsAsync<InvalidOperationException>(() => store.FindPublicAsync(Guid.NewGuid(), ct))).Message;
            await scope.Services.GetRequiredService<IEmailService>().SendEmailAsync("a@example.com", "Hello", "Body", ct);
            captured = scope.Services.GetRequiredService<IOutboundCapture>().Items.Count;
            return scope.Slug;
        }, Ct);

        result.Cleaned.Should().BeTrue("every row is gone and the ledger row with them");
        (await ScratchSeed.LedgerRowsAsync(Store, result.Value!, Ct)).Should().BeEmpty();
        (await ScratchSeed.TotalAsync(host.Services, Store, result.Value!, Ct)).Should().Be(0);
        files.Calls.Should().Be(0, "neither the run nor its clean up asked the real file store anything");
        mail.Sent.Should().BeEmpty();
        refused.Should().Be("Files are not available in a test run.");
        captured.Should().Be(1);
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
