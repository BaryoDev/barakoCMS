using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using BarakoCMS.Files;
using BarakoCMS.Files.Storage;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace BarakoCMS.Tests;

/// <summary>
/// <c>IFileStore.EraseAllAsync</c>, which a tenant erase uses to remove a tenant's files: the
/// bytes go before the record that names them, so a failed delete leaves the record for the next call.
/// </summary>
[Collection("Integration1")]
public class FileStoreEraseTests(IntegrationTestFixture factory)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SpyStorage(Func<string, Task> onDelete) : IFileStorage
    {
        public string Provider => "spy";

        public List<string> Deleted { get; } = [];

        public Task<StoredObjectRef> PutAsync(Stream content, string key, string contentType, bool isPublic, CancellationToken ct = default) =>
            Task.FromResult(new StoredObjectRef(key, null));

        public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public string? PublicUrl(string key, bool isPublic) => null;

        public async Task DeleteAsync(string key, CancellationToken ct = default)
        {
            Deleted.Add(key);
            await onDelete(key);
        }
    }

    private static FileStore StoreFor(IServiceProvider scoped, IFileStorage configured)
    {
        var environment = Substitute.For<IStorageEnvironment>();
        environment.Keys.Returns([]);
        var tenant = scoped.GetRequiredService<TenantContext>();
        var resolver = new FileStorageResolver(
            configured,
            new PostgresFileStorage(scoped.GetRequiredService<IDocumentSession>()),
            [],
            environment,
            scoped.GetRequiredService<IQuerySession>(),
            new MemoryCache(new MemoryCacheOptions()),
            Substitute.For<ISecretProtector>(),
            tenant,
            NullLogger<FileStorageResolver>.Instance);

        return new FileStore(
            scoped.GetRequiredService<IDocumentSession>(), resolver, Substitute.For<IFileScanner>(),
            Substitute.For<IPermissionResolver>(), Substitute.For<ISensitivityService>(),
            new ConfigurationBuilder().Build(), tenant);
    }

    private async Task<string> SeedAsync(int files)
    {
        var slug = $"fe-{Guid.NewGuid():N}"[..16];
        await using var session = factory.Services.GetRequiredService<IDocumentStore>().LightweightSession(slug);
        for (var i = 0; i < files; i++)
        {
            session.Store(new StoredFile { FileName = $"erase-{i}.pdf", Provider = "spy", StorageKey = $"private/{slug}/{i}" });
        }

        await session.SaveChangesAsync(Ct);
        return slug;
    }

    private async Task<long> RecordsAsync(string slug)
    {
        await using var query = factory.Services.GetRequiredService<IDocumentStore>().QuerySession(slug);
        return await query.Query<StoredFile>().LongCountAsync(Ct);
    }

    private static readonly Guid[] NoSkip = [];

    [Fact]
    public async Task A_batch_removes_the_bytes_while_the_record_is_still_there_and_then_the_record()
    {
        var slug = await SeedAsync(3);
        var recordsWhenBytesWentSeen = new List<long>();
        var spy = new SpyStorage(async _ => recordsWhenBytesWentSeen.Add(await RecordsAsync(slug)));

        using var scope = factory.Services.CreateScopeForTenant(slug);
        var first = await StoreFor(scope.ServiceProvider, spy).EraseAllAsync(2, NoSkip, Ct);

        first.Removed.Should().Be(2, "a batch is as large as it was asked to be");
        first.Failed.Should().BeEmpty();
        spy.Deleted.Should().HaveCount(2);
        recordsWhenBytesWentSeen.Should().Equal([3, 3], "bytes are deleted before the records that name them");
        (await RecordsAsync(slug)).Should().Be(1);

        (await StoreFor(scope.ServiceProvider, spy).EraseAllAsync(2, NoSkip, Ct)).Removed.Should().Be(1);
        (await StoreFor(scope.ServiceProvider, spy).EraseAllAsync(2, NoSkip, Ct)).Removed.Should().Be(0);
        (await RecordsAsync(slug)).Should().Be(0);
    }

    [Fact]
    public async Task A_file_whose_bytes_cannot_go_is_reported_and_kept_and_the_rest_of_the_batch_is_removed()
    {
        var slug = await SeedAsync(3);
        var failing = true;
        var spy = new SpyStorage(key => failing && key.EndsWith("/1") ? throw new IOException("storage unavailable") : Task.CompletedTask);

        using var inTenant = factory.Services.CreateScopeForTenant(slug);
        var first = await StoreFor(inTenant.ServiceProvider, spy).EraseAllAsync(10, NoSkip, Ct);

        first.Removed.Should().Be(2, "one file failing does not hold the others back");
        first.Failed.Should().ContainSingle();
        (await RecordsAsync(slug)).Should().Be(1, "a record whose bytes may still exist is kept, so the next call finds it");

        using var skipping = factory.Services.CreateScopeForTenant(slug);
        var skipped = await StoreFor(skipping.ServiceProvider, spy).EraseAllAsync(10, first.Failed, Ct);
        skipped.Removed.Should().Be(0, "a failed id passed back is left out, so the call goes on past it");
        skipped.Failed.Should().BeEmpty();

        failing = false;
        using var again = factory.Services.CreateScopeForTenant(slug);
        (await StoreFor(again.ServiceProvider, spy).EraseAllAsync(10, NoSkip, Ct)).Removed.Should().Be(1);
        (await RecordsAsync(slug)).Should().Be(0);
    }

    [Fact]
    public async Task A_batch_takes_the_files_in_id_order()
    {
        var slug = await SeedAsync(5);
        var all = await IdsAsync(slug);
        var spy = new SpyStorage(_ => Task.CompletedTask);

        using var scope = factory.Services.CreateScopeForTenant(slug);
        await StoreFor(scope.ServiceProvider, spy).EraseAllAsync(2, NoSkip, Ct);

        (await IdsAsync(slug)).Should().Equal(all.Skip(2), "the two lowest ids went, not two picked at random");
    }

    private async Task<List<Guid>> IdsAsync(string slug)
    {
        await using var query = factory.Services.GetRequiredService<IDocumentStore>().QuerySession(slug);
        return [.. (await query.Query<StoredFile>().ToListAsync(Ct)).Select(f => f.Id).Order()];
    }
}
