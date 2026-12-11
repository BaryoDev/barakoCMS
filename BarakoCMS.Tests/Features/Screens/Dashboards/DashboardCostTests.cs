using System.Net;
using BarakoCMS.Tests.Features.Config;
using FluentAssertions;
using Marten;
using barakoCMS.Models;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;
using static BarakoCMS.Tests.Features.Screens.Dashboards.DashboardKit;

namespace BarakoCMS.Tests.Features.Screens.Dashboards;

/// <summary>
/// What a dashboard costs the database to check: a save plans each saved query once for each listed role, whatever
/// the number of tiles that name it, and a plan of a document plans once for each role and query of the whole document (#1202).
/// The ceilings are worked out from the code (a plan is a handful of reads, 10 at the most) and not measured: the count of a run
/// is in the failure message when one is broken.
/// </summary>
[Collection("Integration1")]
public class DashboardCostTests
{
    private const int Roles = 20;
    private const int TilesPerDashboard = 12;

    /// <summary>The most commands one plan of a query for one role may run: the user, the type, the zone and the lookups of its measures.</summary>
    private const int PerPlan = 10;

    private readonly DashboardKit _kit;
    private readonly ConfigCallers _callers;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _host;

    public DashboardCostTests(IntegrationTestFixture fixture)
    {
        _kit = new DashboardKit(fixture);
        _callers = new ConfigCallers(fixture);
        _host = fixture.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.ConfigureMarten(options => options.Logger(_logger))));
    }

    private sealed record Tenant12(string Tenant, string[] Roles, string[] Queries, HttpClient Admin);

    /// <summary>A tenant with 20 roles that read a type and 12 saved aggregate queries over it.</summary>
    private async Task<Tenant12> TenantAsync()
    {
        var tenant = await _kit.Screens.TenantAsync();
        var type = await _kit.Screens.TypeAsync(tenant);
        var roles = new List<string>();
        for (var i = 0; i < Roles; i++)
        {
            roles.Add((await _kit.Screens.RoleAsync(tenant, [ScreenKit.Reads(type.Name)])).Name);
        }

        var queries = new List<string>();
        for (var i = 0; i < TilesPerDashboard; i++)
        {
            queries.Add(await _kit.QueryAsync(tenant, type.Name, [new QueryMeasure { Fn = "count", As = "n" }]));
        }

        return new Tenant12(tenant, [.. roles], [.. queries], await _callers.SuperAdminAsync(tenant, _host));
    }

    private static object[] Tiles(IEnumerable<string> queries) => [.. queries.Select((q, i) => Number($"t{i}", q, "n"))];

    /// <summary>The commands of one save, and how many of them came after the one that takes the screens lock.</summary>
    private async Task<(int Total, int AfterLock)> CommandsOfSaveAsync(Tenant12 t, IEnumerable<string> queries)
    {
        var slug = NewSlug();
        _logger.Commands.Clear();
        var (status, text) = await TrySaveAsync(t.Admin, Dashboard(slug, t.Roles, Tiles(queries)));
        status.Should().Be(HttpStatusCode.OK, text);
        var sent = _logger.Commands.Select(c => c.Sql).ToList();
        var lockAt = sent.FindIndex(sql => sql.Contains("pg_advisory_xact_lock", StringComparison.Ordinal));
        lockAt.Should().BeGreaterThanOrEqualTo(0, "the save takes the tenant's screens lock");
        return (sent.Count, sent.Count - lockAt - 1);
    }

    [Fact]
    public async Task A_save_plans_a_query_once_for_each_role_however_many_tiles_name_it_and_the_worst_save_stays_under_its_ceiling()
    {
        var t = await TenantAsync();

        var one = await CommandsOfSaveAsync(t, [t.Queries[0]]);
        var sameQuery = await CommandsOfSaveAsync(t, Enumerable.Repeat(t.Queries[0], TilesPerDashboard));
        var worst = await CommandsOfSaveAsync(t, t.Queries);

        one.Total.Should().BeGreaterThan(Roles, "the control: the counter sees at least one plan for each of the 20 roles");
        (sameQuery.Total - one.Total).Should().BeLessThanOrEqualTo(2 * (TilesPerDashboard - 1),
            $"12 tiles over one query ran {sameQuery.Total} commands and 1 tile ran {one.Total}: a plan for each tile would add 20 plans for each extra tile");
        worst.Total.Should().BeLessThanOrEqualTo(one.Total + (TilesPerDashboard - 1) * Roles * PerPlan,
            $"12 tiles over 12 queries for 20 roles ran {worst.Total} commands and 1 tile ran {one.Total}");
        worst.Total.Should().BeLessThanOrEqualTo(2500, $"the worst legal save ran {worst.Total} commands");
        worst.AfterLock.Should().BeLessThanOrEqualTo(60,
            $"the plans run before the lock is taken, so only the slug and count checks, the writes and the answer follow it: {worst.AfterLock} of {worst.Total} did");
    }

    [Fact]
    public async Task A_plan_of_a_document_of_100_dashboards_plans_each_role_and_query_once_for_the_whole_document()
    {
        var t = await TenantAsync();
        object Document(int count) => new
        {
            version = 1,
            screens = Enumerable.Range(0, count).ToDictionary(i => $"dash-{i:000}", i => (object)Dashboard($"dash-{i:000}", t.Roles, Tiles(t.Queries))),
        };

        async Task<int> CommandsOfPlanAsync(int count)
        {
            _logger.Commands.Clear();
            var (response, plan) = await PlanAsync(t.Admin, Document(count));
            response.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
            Errors(plan).Should().BeEmpty();
            Changes(plan).Should().HaveCount(count);
            return _logger.Commands.Count;
        }

        var one = await CommandsOfPlanAsync(1);
        var many = await CommandsOfPlanAsync(100);

        one.Should().BeGreaterThan(Roles, "the control: the counter sees the plans");
        (many - one).Should().BeLessThanOrEqualTo(3 * 99,
            $"100 dashboards ran {many} commands and 1 ran {one}: a plan for each dashboard would add 240 plans each");
    }
}
