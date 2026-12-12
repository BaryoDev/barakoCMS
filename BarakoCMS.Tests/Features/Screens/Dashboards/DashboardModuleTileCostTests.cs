using System.Net;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using barakoCMS.Features.Screens;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// A tile whose module is gone answers its 403 after the reads a missing tile or a hidden dashboard makes for its 404, and with no more, so a read does not tell them apart (#1202).
/// </summary>
[Collection("Integration1")]
public class DashboardModuleTileCostTests
{
    private readonly ModuleTileKit _kit;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);

    public DashboardModuleTileCostTests(IntegrationTestFixture fixture) =>
        _kit = new ModuleTileKit(fixture, services => services.ConfigureMarten(options => options.Logger(_logger)));

    [Fact]
    public async Task A_source_that_is_not_installed_does_no_more_reads_than_a_missing_tile_or_a_hidden_dashboard()
    {
        var shop = await _kit.Tiles.ShopAsync();
        var listed = await _kit.ViewerAsync(shop);
        var unlisted = await _kit.ViewerAsync(shop);
        var users = new[] { ModuleTileKit.UserIdOf(listed.Client), ModuleTileKit.UserIdOf(unlisted.Client) };
        var slug = NewSlug();
        await _kit.Tiles.Kit.StoreAsync(shop.Tenant, slug, [listed.Role.Id], new ScreenTile
        {
            Name = "gone", Kind = ScreenTileKinds.Number, Title = "gone", Measure = "total", Source = "Gone.revenue",
        });

        async Task<(HttpStatusCode Status, int Reads)> ReadsAsync(HttpClient client, string url)
        {
            _logger.Commands.Clear();
            var got = await FetchAsync(client, url);
            var reads = _logger.Commands.Count(c => c.Parameters.Any(p =>
                p.Contains(shop.Tenant, StringComparison.Ordinal) || users.Any(u => p.Contains(u, StringComparison.OrdinalIgnoreCase))));
            return (got.Status, reads);
        }

        // The first fetch of each kind fills what the host keeps between requests.
        await ReadsAsync(listed.Client, Url(slug, "gone"));
        await ReadsAsync(listed.Client, Url(slug, "nope"));
        await ReadsAsync(unlisted.Client, Url(slug, "gone"));

        var notInstalled = await ReadsAsync(listed.Client, Url(slug, "gone"));
        var missingTile = await ReadsAsync(listed.Client, Url(slug, "nope"));
        var hidden = await ReadsAsync(unlisted.Client, Url(slug, "gone"));

        notInstalled.Status.Should().Be(HttpStatusCode.Forbidden);
        missingTile.Status.Should().Be(HttpStatusCode.NotFound);
        hidden.Status.Should().Be(HttpStatusCode.NotFound);
        notInstalled.Reads.Should().BeGreaterThan(1, "the screen and the caller's roles are read, so a count of one would mean this stopped looking");
        missingTile.Reads.Should().Be(notInstalled.Reads);
        hidden.Reads.Should().Be(notInstalled.Reads);
    }
}
