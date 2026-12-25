using System.Net;
using BarakoCMS.Tests.Features.Screens;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using FluentAssertions;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using static BarakoCMS.Tests.Features.Config.ConfigCallers;
using static BarakoCMS.Tests.Features.Config.Screens.ScreenConfigKit;

namespace BarakoCMS.Tests.Features.Config.Screens;

/// <summary>
/// What a plan of the screens section costs the database, and what it holds while it runs (#1202). The checks
/// of a document read the tenant's types and roles once, so a plan's reads do not grow with its screens.
/// </summary>
[Collection("Integration2")]
public class ScreenConfigCostTests
{
    private readonly IntegrationTestFixture _fixture;
    private readonly ScreenConfigKit _kit;
    private readonly CapturingMartenLogger _logger = new(keepRaw: false);
    private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _host;

    public ScreenConfigCostTests(IntegrationTestFixture fixture)
    {
        _fixture = fixture;
        _kit = new ScreenConfigKit(fixture);
        _host = fixture.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.RemoveStartupNotices().ConfigureMarten(options => options.Logger(_logger))));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Screens spread over two types and three roles that read both.</summary>
    private static Dictionary<string, object> Screens(int count, string[] types, string[] roles) =>
        Enumerable.Range(0, count).ToDictionary(
            i => $"cost-{i:000}", i => (object)Body(types[i % types.Length], ["Title", "Notes"], [roles[i % roles.Length], roles[(i + 1) % roles.Length]]));

    private async Task<int> SelectsOfPlanAsync(int count, string[] types, string[] roles, HttpClient admin)
    {
        _logger.Commands.Clear();
        var (planned, plan) = await PlanAsync(admin, new { version = 1, screens = Screens(count, types, roles) });
        planned.StatusCode.Should().Be(HttpStatusCode.OK, plan.ToString());
        Errors(plan).Should().BeEmpty();
        Changes(plan).Should().HaveCount(count, "every screen is new, so each is planned");
        return _logger.Commands.Count(c => c.Sql.TrimStart().StartsWith("select", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_reads_of_a_plan_do_not_grow_with_the_number_of_screens_it_checks()
    {
        var tenant = await _kit.Screens.TenantAsync();
        var first = await _kit.Screens.TypeAsync(tenant);
        var second = await _kit.Screens.TypeAsync(tenant);
        var roles = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            roles.Add((await _kit.Screens.RoleAsync(tenant, [ScreenKit.Reads(first.Name), ScreenKit.Reads(second.Name)])).Name);
        }

        var admin = await _kit.Callers.SuperAdminAsync(tenant, _host);
        string[] types = [first.Name, second.Name];

        var few = await SelectsOfPlanAsync(4, types, [.. roles], admin);
        var many = await SelectsOfPlanAsync(20, types, [.. roles], admin);

        few.Should().BeGreaterThan(0, "the control: the counter sees the plan's reads");
        (many - few).Should().BeLessThanOrEqualTo(2 * (20 - 4), $"a plan of 20 screens read {many} times and one of 4 read {few}: a check that asks the database again per screen would add several reads each");
    }

    [Fact]
    public async Task A_plan_that_finds_errors_does_not_take_the_screens_lock_and_does_not_wait_for_it()
    {
        var w = await _kit.WorldAsync();
        var person = await _kit.PersonAsync(w.Tenant);
        using var scope = _kit.ScopeFor(w.Tenant);
        var engine = scope.ServiceProvider.GetRequiredService<ConfigEngine>();
        var broken = Json(new { version = 1, screens = new Dictionary<string, object> { [ScreenKit.Slug("bad")] = Body("no-such-type", ["Title"], [w.Clerk.Name]) } });

        // Another request is saving a screen and holds the tenant's lock until the end of its transaction.
        await using var connection = _fixture.Services.GetRequiredService<IDocumentStore>().Storage.Database.CreateConnection();
        await connection.OpenAsync(Ct);
        await using var holder = await connection.BeginTransactionAsync(Ct);
        await using (var lockIt = connection.CreateCommand())
        {
            lockIt.Transaction = holder;
            lockIt.CommandText = "select pg_advisory_xact_lock(hashtextextended(@name, 0))";
            var name = lockIt.CreateParameter();
            name.ParameterName = "name";
            name.Value = $"barakocms:screens:{w.Tenant}";
            lockIt.Parameters.Add(name);
            await lockIt.ExecuteNonQueryAsync(Ct);
        }

        // A plan that would wait for it waits until the guard cancels it, and fails there.
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var result = await engine.RunAsync(broken, ConfigCaller.ForUser(person), apply: false, allowDestructive: false, guard.Token);

        result.StatusCode.Should().Be(200);
        result.Response.Sections.Should().ContainSingle(s => s.Section == "screens").Which.Errors.Should().ContainSingle();
    }

    [Fact]
    public async Task The_errors_a_plan_lists_are_100_then_up_to_two_lines_that_count_the_rest()
    {
        var w = await _kit.WorldAsync();
        var screens = Enumerable.Range(0, 100).ToDictionary(
            i => $"bulk-{i:000}", i => (object)Body(w.Type.Name, ["Title"], [w.Clerk.Name], kind: "grid", order: -1, title: "   "));

        var (_, plan) = await PlanAsync(w.Admin, new { version = 1, screens });

        var errors = Errors(plan);
        errors.Should().HaveCount(102, "3 errors a screen: the 34th screen reaches 102, which is cut to 100, and the other 66 screens are counted");
        errors.Take(100).Should().OnlyContain(e => e.StartsWith("'bulk-", StringComparison.Ordinal));
        errors[100].Should().Be("2 more errors are not listed.");
        errors[101].Should().Be("66 more screens are not checked, since the errors above fill the list.");
    }

    [Fact]
    public async Task An_apply_counts_the_tenants_screens_again_under_the_lock_and_refuses_what_would_leave_more_than_100()
    {
        var w = await _kit.WorldAsync();
        var person = ConfigCaller.ForUser(await _kit.PersonAsync(w.Tenant));
        using var scope = _kit.ScopeFor(w.Tenant);
        var provider = scope.ServiceProvider.GetServices<IConfigProvider>().OfType<barakoCMS.Features.Screens.ScreenConfigProvider>().Single();
        var added = ScreenKit.Slug("late");
        var desired = new Dictionary<string, System.Text.Json.JsonElement> { [added] = Json(Body(w.Type.Name, ["Title"], [w.Clerk.Name])) };
        var plan = await provider.PlanAsync(desired, person, Ct);

        // While the plan waits to be applied, other saves fill the tenant, as the routes may since a plan holds no lock.
        var others = Enumerable.Range(0, 100).Select(i => (object)new barakoCMS.Features.Screens.ScreenDefinition
        {
            Id = Guid.NewGuid(), Slug = $"other-{i:000}", Title = "Other", Kind = "list", ContentType = w.Type.Name,
            Fields = [new barakoCMS.Features.Screens.ScreenField { Name = "Title" }], RoleIds = [w.Clerk.Id.ToString()],
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }).ToArray();
        await _kit.Callers.StoreInTenantAsync(w.Tenant, others);
        var refused = await provider.ApplyAsync(plan, person, Ct);

        plan.Changes.Should().ContainSingle().Which.Key.Should().Be(added);
        plan.Errors.Should().BeEmpty();
        refused.Should().ContainSingle().Which.Should().Contain("would leave 101");
        (await _kit.StoredAsync(w.Tenant)).Should().HaveCount(100).And.NotContain(s => s.Slug == added);
    }
}
