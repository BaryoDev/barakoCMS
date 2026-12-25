using System.Net;
using System.Text.Json;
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
/// </summary>
/// <remarks>
/// Counts are exact, not ceilings. A save of n queries for r roles is taken to cost F + rR + nQ + nrP commands: F the fixed
/// reads and writes, R the reading of one role, Q the lookup of one query, P one plan of one query for one role. The four are
/// worked out from saves of 1 and 2 queries for 1 and 2 roles, and the larger saves must cost exactly what the formula gives,
/// so a run that breaks it states the real count. Counted are the commands that name the tenant or the saving person's id:
/// the second takes in the loads of the user and its membership, which are not kept per tenant and so carry only the id. The
/// host's startup notices do name the tenant, so the host is built without them, and every count is taken after a first save
/// has filled what the host keeps between requests.
/// </remarks>
[Collection("Integration1")]
public class DashboardCostTests
{
    private const int Roles = 20;
    private const int TilesPerDashboard = 12;
    private const string QueriesTable = "mt_doc_query_definitions";

    private readonly DashboardKit _kit;
    private readonly ConfigCallers _callers;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _host;

    public DashboardCostTests(IntegrationTestFixture fixture)
    {
        _kit = new DashboardKit(fixture);
        _callers = new ConfigCallers(fixture);
        _host = fixture.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.RemoveStartupNotices().ConfigureMarten(options => options.Logger(_logger))));
    }

    private sealed record Tenant12(string Tenant, string[] Roles, string[] Queries, HttpClient Admin, string UserId);

    private sealed record Cost(int Total, int AfterLock);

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

        var admin = await _callers.SuperAdminAsync(tenant, _host);
        return new Tenant12(tenant, [.. roles], [.. queries], admin, UserIdOf(admin));
    }

    private static object[] Tiles(IEnumerable<string> queries) => [.. queries.Select((q, i) => Number($"t{i}", q, "n"))];

    /// <summary>The text of each command since the last clear that names the tenant or the saving person, in the order they were sent.</summary>
    private List<string> SentFor(Tenant12 t) =>
        [.. _logger.Commands
            .Where(c => c.Parameters.Any(p => p.Contains(t.Tenant, StringComparison.Ordinal) || p.Contains(t.UserId, StringComparison.OrdinalIgnoreCase)))
            .Select(c => c.Sql)];

    /// <summary>The <c>UserId</c> claim of the caller's token, the id the person's own documents are loaded by.</summary>
    private static string UserIdOf(HttpClient client)
    {
        var payload = client.DefaultRequestHeaders.Authorization!.Parameter!.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=')));
        return claims.RootElement.GetProperty("UserId").GetString()!;
    }

    /// <summary>The commands of one save, and how many of them came after the one that takes the screens lock.</summary>
    private async Task<Cost> CommandsOfSaveAsync(Tenant12 t, IEnumerable<string> queries, int roles)
    {
        _logger.Commands.Clear();
        var (status, text) = await TrySaveAsync(t.Admin, Dashboard(NewSlug(), t.Roles[..roles], Tiles(queries)));
        status.Should().Be(HttpStatusCode.OK, text);
        var sent = SentFor(t);
        var lockAt = sent.FindIndex(sql => sql.Contains("pg_advisory_xact_lock", StringComparison.Ordinal));
        lockAt.Should().BeGreaterThanOrEqualTo(0, "the save takes the tenant's screens lock");
        return new Cost(sent.Count, sent.Count - lockAt - 1);
    }

    [Fact]
    public async Task A_save_plans_a_query_once_for_each_role_however_many_tiles_name_it_and_the_worst_save_costs_what_the_formula_gives()
    {
        var t = await TenantAsync();
        await CommandsOfSaveAsync(t, t.Queries, Roles);

        var c11 = await CommandsOfSaveAsync(t, t.Queries[..1], 1);
        var c21 = await CommandsOfSaveAsync(t, t.Queries[..2], 1);
        var c12 = await CommandsOfSaveAsync(t, t.Queries[..1], 2);
        var c22 = await CommandsOfSaveAsync(t, t.Queries[..2], 2);
        var p = c22.Total - c21.Total - c12.Total + c11.Total;
        var r = c12.Total - c11.Total - p;
        var q = c21.Total - c11.Total - p;
        var units = $"F + rR + nQ + nrP with F = {c11.Total - r - q - p}, R = {r}, Q = {q}, P = {p}";

        var sameQuery = await CommandsOfSaveAsync(t, Enumerable.Repeat(t.Queries[0], TilesPerDashboard), Roles);
        var worst = await CommandsOfSaveAsync(t, t.Queries, Roles);

        p.Should().BeGreaterThan(0, $"the control: one plan of a query for a role costs commands the counter sees ({units})");
        sameQuery.Total.Should().Be(c11.Total + (Roles - 1) * (r + p),
            $"12 tiles over one query for 20 roles cost what 1 tile does, {units}, n = 1, r = 20");
        worst.Total.Should().Be(c11.Total + (Roles - 1) * r + (TilesPerDashboard - 1) * q + (TilesPerDashboard * Roles - 1) * p,
            $"12 tiles over 12 queries for 20 roles plan 240 times, {units}, n = 12, r = 20");
        worst.AfterLock.Should().Be(c11.AfterLock,
            $"the plans run before the lock is taken, so what follows it does not grow with the plans: {worst.AfterLock} of {worst.Total} did");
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

        async Task<int> SentOnceAsync(int count)
        {
            _logger.Commands.Clear();
            var (response, plan) = await PlanAsync(t.Admin, Document(count));
            response.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
            Errors(plan).Should().BeEmpty();
            Changes(plan).Should().HaveCount(count);
            return SentFor(t).Count;
        }

        // The host keeps some answers between requests (the session epoch of the caller lives 30 seconds) and runs work of
        // its own, and a slow run can let either land inside the measured plan, which adds commands that name the tenant
        // or the person (#1642 was the same on the tile fetch). Such commands only add, so the fewest of three plans of
        // the same document is what the plan itself costs. A plan that runs again for each dashboard adds at least 20
        // commands a dashboard on every attempt, so it is not hidden by taking the fewest.
        async Task<int> CommandsOfPlanAsync(int count)
        {
            var least = int.MaxValue;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                least = Math.Min(least, await SentOnceAsync(count));
            }

            return least;
        }

        var one = await CommandsOfPlanAsync(1);
        var two = await CommandsOfPlanAsync(2);
        var many = await CommandsOfPlanAsync(100);
        var each = two - one;

        one.Should().BeGreaterThan(Roles, "the control: the counter sees the plans of one dashboard, one for each of the 20 roles at least");
        each.Should().BeLessThan(Roles, $"a second dashboard over the same queries and roles ran {each} commands more: a plan again for each role would be 20 or more");
        many.Should().Be(one + (100 - 1) * each, $"a document of k dashboards costs G + kD with G = {one - each} and D = {each}");
    }

    [Fact]
    public async Task A_taken_slug_and_a_missing_screen_are_answered_before_any_saved_query_is_read()
    {
        var t = await TenantAsync();
        var slug = NewSlug();

        async Task<(HttpStatusCode Status, List<string> Sent)> SentAsync(Func<Task<(HttpStatusCode, string)>> send)
        {
            _logger.Commands.Clear();
            var (status, _) = await send();
            return (status, SentFor(t));
        }

        var saved = await SentAsync(() => TrySaveAsync(t.Admin, Dashboard(slug, t.Roles, Tiles(t.Queries))));
        var taken = await SentAsync(() => TrySaveAsync(t.Admin, Dashboard(slug, t.Roles, Tiles(t.Queries))));
        var missing = await SentAsync(async () =>
        {
            var response = await ScreenKit.ReplaceAsync(t.Admin, NewSlug(), Dashboard(slug, t.Roles, Tiles(t.Queries)));
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ScreenKit.Ct));
        });

        saved.Status.Should().Be(HttpStatusCode.OK);
        saved.Sent.Should().Contain(sql => sql.Contains(QueriesTable, StringComparison.Ordinal), "the control: a save reads the saved queries");
        taken.Status.Should().Be(HttpStatusCode.Conflict);
        taken.Sent.Should().NotBeEmpty().And.NotContain(sql => sql.Contains(QueriesTable, StringComparison.Ordinal), "a taken slug is answered first");
        missing.Status.Should().Be(HttpStatusCode.NotFound);
        missing.Sent.Should().NotBeEmpty().And.NotContain(sql => sql.Contains(QueriesTable, StringComparison.Ordinal), "a screen that is not there is answered first");
    }
}
