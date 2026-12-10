using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// The start check names a stored tenant whose handle holds the reserved prefix, so an operator sees it before the
/// tenant silently stops working.
/// </summary>
/// <remarks>Serial: the check reads every tenant, and a tenant this test stores would fail another class's start check.</remarks>
[Collection("IntegrationSerial")]
public class ScratchPrefixCheckTests : IAsyncLifetime
{
    private readonly IntegrationTestFixture _fixture;
    private readonly List<string> _slugs = [];

    public ScratchPrefixCheckTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IDocumentStore Store => _fixture.Services.GetRequiredService<IDocumentStore>();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await using var session = Store.LightweightSession();
        foreach (var slug in _slugs)
        {
            session.DeleteWhere<Tenant>(t => t.Slug == slug);
        }

        await session.SaveChangesAsync();
    }

    private async Task StoreAsync(string slug, TenantStatus status = TenantStatus.Active)
    {
        _slugs.Add(slug);
        await using var session = Store.LightweightSession();
        session.Store(new Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, Status = status });
        await session.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task A_registry_with_no_such_tenant_passes()
    {
        await StoreAsync($"acme-{ScratchTenants.Prefix}club");

        var act = async () => await ScratchPrefixCheck.AssertAsync(Store, Ct);

        await act.Should().NotThrowAsync("the prefix has to be at the start");
    }

    [Fact]
    public async Task A_tenant_that_starts_with_the_prefix_stops_the_start_and_the_message_names_it_and_what_to_do()
    {
        var slug = $"{ScratchTenants.Prefix}old-{Guid.NewGuid():N}"[..24];
        await StoreAsync(slug);

        var act = async () => await ScratchPrefixCheck.AssertAsync(Store, Ct);

        var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;
        thrown.Message.Should().Contain($"'{slug}'").And.Contain(ScratchTenants.Prefix)
            .And.Contain("docs/upgrading-to-6.0.md").And.Contain("another handle");
    }

    [Fact]
    public async Task An_erased_tenant_with_the_prefix_holds_no_data_and_does_not_stop_the_start()
    {
        await StoreAsync($"{ScratchTenants.Prefix}gone-{Guid.NewGuid():N}"[..24], TenantStatus.Erased);

        var act = async () => await ScratchPrefixCheck.AssertAsync(Store, Ct);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void The_message_lists_each_tenant_it_was_given()
    {
        ScratchPrefixCheck.MessageFor(["cfgtest-a", "cfgtest-b"]).Should().Contain("'cfgtest-a', 'cfgtest-b'");
    }
}
