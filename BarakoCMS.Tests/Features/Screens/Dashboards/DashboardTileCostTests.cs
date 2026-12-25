using System.Net;
using System.Text.Json;
using BarakoCMS.Tests.Features.Config;
using FluentAssertions;
using Marten;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.TileKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// The three ways a tile fetch answers 404 do the same reads, so the time it takes does not say whether the slug is a
/// dashboard the caller is not on (#1202).
/// </summary>
[Collection("Integration1")]
public class DashboardTileCostTests
{
    private readonly TileKit _tiles;
    private readonly ConfigCallers _callers;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _host;

    public DashboardTileCostTests(IntegrationTestFixture fixture)
    {
        _tiles = new TileKit(fixture);
        _callers = new ConfigCallers(fixture);
        _host = fixture.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.RemoveStartupNotices().ConfigureMarten(options => options.Logger(_logger))));
    }

    /// <summary>The <c>UserId</c> claim of the caller's token, the id the person's own documents are loaded by.</summary>
    private static string UserIdOf(HttpClient client)
    {
        var payload = client.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
        return claims.RootElement.GetProperty("UserId").GetString()!;
    }

    [Fact]
    public async Task A_missing_slug_a_hidden_dashboard_and_a_missing_tile_each_do_the_same_reads()
    {
        var shop = await _tiles.ShopAsync();
        var listed = await _tiles.ViewerAsync(shop);
        var unlisted = await _tiles.ViewerAsync(shop);
        var query = await _tiles.QueryAsync(shop, Measures());
        var slug = await _tiles.SaveAsync(shop, [listed.Role.Name], [Number("paid", query)]);
        var onListed = await _callers.ClientAsync(shop.Tenant, [], [listed.Role.Id], _host);
        var onUnlisted = await _callers.ClientAsync(shop.Tenant, [], [unlisted.Role.Id], _host);
        var users = new[] { UserIdOf(onListed), UserIdOf(onUnlisted) };

        async Task<(HttpStatusCode Status, int Reads)> ReadsAsync(HttpClient client, string url)
        {
            // The host keeps some answers between requests, and one of them (the session epoch of the caller, which
            // lives 30 seconds) is read again when it has expired. An unmeasured fetch of the same call just before
            // the measured one fills them, so what is counted is the reads every request of the kind does and not
            // the age of a cache.
            await FetchAsync(client, url);
            _logger.Commands.Clear();
            var got = await FetchAsync(client, url);
            var reads = _logger.Commands.Count(c => c.Parameters.Any(p =>
                p.Contains(shop.Tenant, StringComparison.Ordinal) || users.Any(u => p.Contains(u, StringComparison.OrdinalIgnoreCase))));
            return (got.Status, reads);
        }

        var hidden = await ReadsAsync(onUnlisted, Url(slug, "paid"));
        var wrongTile = await ReadsAsync(onListed, Url(slug, "nope"));
        var missing = await ReadsAsync(onUnlisted, Url(NewSlug(), "paid"));

        hidden.Status.Should().Be(HttpStatusCode.NotFound);
        wrongTile.Status.Should().Be(HttpStatusCode.NotFound);
        missing.Status.Should().Be(HttpStatusCode.NotFound);
        hidden.Reads.Should().BeGreaterThan(1, "the screen and the caller's roles are read, so a count of one would mean this stopped looking");
        wrongTile.Reads.Should().Be(hidden.Reads);
        missing.Reads.Should().Be(hidden.Reads);
    }
}
