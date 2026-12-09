using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Features.Accounts.Aggregate;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FluentAssertions;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BarakoCMS.Tests.Features.Accounts;

/// <summary>
/// One aggregate over the tenants of an account that share a content type (#946). Every figure is
/// worked out by hand from the rows seeded here, and every tenant of another account holds rows
/// that would change the answer if they leaked in.
/// </summary>
[Collection("Integration2")]
public class AccountAggregateTests
{
    private readonly IntegrationTestFixture _fixture;
    private static int _ipCounter;

    public AccountAggregateTests(IntegrationTestFixture fixture) => _fixture = fixture;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..16];

    private static string NextIp() => $"198.51.100.{Interlocked.Increment(ref _ipCounter) % 250 + 1}";

    private static readonly object[] SumAndCount =
    [
        new { fn = "sum", field = "Total", @as = "total" },
        new { fn = "count", field = (string?)null, @as = "orders" },
    ];

    // ---- the totals -------------------------------------------------------------------------

    [Fact]
    public async Task A_manager_gets_totals_across_three_tenants_with_a_row_per_tenant_and_group()
    {
        var (account, type, a, b, c) = await ThreeTenantsAsync(("A", 10m), ("B", 5m));
        await SeedAsync(b, type, ("A", 20m));
        await SeedAsync(c, type, ("A", 1m), ("B", 2m), ("B", 3m));
        var other = await TenantAsync((await AccountAsync()).Id);
        await SeedAsync(other, type, ("A", 1000m));
        var manager = await ReaderManagerAsync(account.Id, type);

        var (status, body) = await RunAsync(manager, account.Slug, new
        {
            contentType = type, groupBy = new[] { new { field = "Customer" } }, measures = SumAndCount,
        });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("complete").GetBoolean().Should().BeTrue();
        var totals = body.GetProperty("totals");
        totals.GetProperty("total").GetDecimal().Should().Be(41m, "10+5+20+1+2+3, and not the 1000 of another account's tenant");
        totals.GetProperty("orders").GetDecimal().Should().Be(6m);

        var rows = body.GetProperty("rows").EnumerateArray().ToList();
        rows.Should().HaveCount(5, "a has two groups, b one and c two");
        rows.Select(r => r.GetProperty("tenant").GetString()).Should().OnlyContain(t => t == a || t == b || t == c);
        Cell(rows, a, "A").GetProperty("total").GetDecimal().Should().Be(10m);
        Cell(rows, a, "B").GetProperty("total").GetDecimal().Should().Be(5m);
        Cell(rows, b, "A").GetProperty("total").GetDecimal().Should().Be(20m);
        Cell(rows, c, "A").GetProperty("orders").GetDecimal().Should().Be(1m);
        Cell(rows, c, "B").GetProperty("total").GetDecimal().Should().Be(5m);

        var tenants = body.GetProperty("tenants").EnumerateArray().ToList();
        tenants.Should().HaveCount(3);
        tenants.Should().OnlyContain(t => t.GetProperty("status").GetString() == "ok");
        Tenant(tenants, c).GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(6m);
        Tenant(tenants, c).GetProperty("groups").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Without_a_grouping_the_rows_are_one_per_tenant_and_the_totals_add_them_up()
    {
        var (account, type, a, b, c) = await ThreeTenantsAsync(("A", 10m), ("B", 5m));
        await SeedAsync(b, type, ("A", 20m));
        await SeedAsync(c, type, ("A", 1m));
        var manager = await ReaderManagerAsync(account.Id, type);

        var (status, body) = await RunAsync(manager, account.Slug, new { contentType = type, measures = SumAndCount });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var rows = body.GetProperty("rows").EnumerateArray().ToList();
        rows.Should().HaveCount(3);
        RowOf(rows, a).GetProperty("total").GetDecimal().Should().Be(15m);
        RowOf(rows, b).GetProperty("orders").GetDecimal().Should().Be(1m);
        RowOf(rows, c).GetProperty("total").GetDecimal().Should().Be(1m);
        body.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(36m);
    }

    [Fact]
    public async Task An_average_is_weighted_by_the_values_behind_it_and_the_weight_is_not_returned()
    {
        var (account, type, a, b, _) = await ThreeTenantsAsync(("A", 10m), ("A", 20m));
        await SeedAsync(b, type, ("A", 30m));
        var manager = await ReaderManagerAsync(account.Id, type);

        var (status, body) = await RunAsync(manager, account.Slug, new
        {
            contentType = type,
            measures = new object[]
            {
                new { fn = "avg", field = "Total", @as = "average" },
                new { fn = "min", field = "Total", @as = "smallest" },
                new { fn = "max", field = "Total", @as = "largest" },
            },
        });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var totals = body.GetProperty("totals");
        totals.GetProperty("average").GetDecimal().Should().Be(20m, "60 over 3 values, where an average of the tenants' averages (15 and 30) is 22.5");
        totals.GetProperty("smallest").GetDecimal().Should().Be(10m);
        totals.GetProperty("largest").GetDecimal().Should().Be(30m);
        totals.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("average", "smallest", "largest");

        var rows = body.GetProperty("rows").EnumerateArray().ToList();
        RowOf(rows, a).GetProperty("average").GetDecimal().Should().Be(15m);
        RowOf(rows, b).GetProperty("average").GetDecimal().Should().Be(30m);
        RowOf(rows, a).EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("average", "smallest", "largest");
    }

    [Fact]
    public async Task A_platform_admin_gets_the_same_totals()
    {
        var (account, type, _, b, _) = await ThreeTenantsAsync(("A", 10m));
        await SeedAsync(b, type, ("A", 20m));
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var (status, body) = await RunAsync(admin, account.Slug, new { contentType = type, measures = SumAndCount });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(30m);
        body.GetProperty("rows").GetArrayLength().Should().Be(3);
    }

    // ---- who may ask ------------------------------------------------------------------------

    [Fact]
    public async Task A_tenant_admin_of_a_tenant_in_the_account_gets_403_and_no_figures()
    {
        var (account, type, a, _, _) = await ThreeTenantsAsync(("A", 10m));
        var tenantAdmin = await TenantAdminAsync(a);

        var res = await tenantAdmin.PostAsJsonAsync($"/api/accounts/{account.Slug}/aggregate",
            new { contentType = type, measures = SumAndCount }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await res.Content.ReadAsStringAsync(Ct)).Should().NotContain("total");

        var control = await RunAsync(await ReaderManagerAsync(account.Id, type), account.Slug,
            new { contentType = type, measures = SumAndCount });
        control.Status.Should().Be(HttpStatusCode.OK, "the same request from a manager runs");
    }

    [Fact]
    public async Task A_manager_of_another_account_gets_404_for_this_account()
    {
        var (account, type, _, _, _) = await ThreeTenantsAsync(("A", 10m));
        var theirs = await AccountAsync();
        var outsider = await ReaderManagerAsync(theirs.Id, type);

        var res = await outsider.PostAsJsonAsync($"/api/accounts/{account.Slug}/aggregate",
            new { contentType = type, measures = SumAndCount }, Ct);

        res.StatusCode.Should().Be(HttpStatusCode.NotFound, "the account is not one this caller manages");
    }

    [Fact]
    public async Task A_content_type_the_account_does_not_own_is_a_404_even_when_a_tenant_has_its_own_of_that_name()
    {
        var (account, _, a, _, _) = await ThreeTenantsAsync(("A", 10m));
        var own = Unique("own");
        await StoreInTenantAsync(a, OrderType(own), Order(own, "A", 5m));
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var tenantType = await admin.PostAsJsonAsync($"/api/accounts/{account.Slug}/aggregate",
            new { contentType = own, measures = SumAndCount }, Ct);
        var unknown = await admin.PostAsJsonAsync($"/api/accounts/{account.Slug}/aggregate",
            new { contentType = Unique("nope"), measures = SumAndCount }, Ct);

        tenantType.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- tenants that do not contribute -----------------------------------------------------

    [Fact]
    public async Task A_tenant_with_no_entries_is_listed_with_zeros_and_a_suspended_one_is_listed_as_skipped()
    {
        var (account, type, a, empty, _) = await ThreeTenantsAsync(("A", 10m));
        var suspended = await TenantAsync(account.Id, status: TenantStatus.Suspended);
        await SeedAsync(suspended, type, ("A", 500m));
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var (status, body) = await RunAsync(admin, account.Slug, new { contentType = type, measures = SumAndCount });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        var tenants = body.GetProperty("tenants").EnumerateArray().ToList();
        tenants.Should().HaveCount(4);
        Tenant(tenants, empty).GetProperty("status").GetString().Should().Be("ok");
        Tenant(tenants, suspended).GetProperty("status").GetString().Should().Be("skipped");
        Tenant(tenants, suspended).GetProperty("reason").GetString().Should().Contain("suspended");
        body.GetProperty("complete").GetBoolean().Should().BeFalse("a tenant was left out");
        body.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(10m, "the suspended tenant's 500 is not in it");

        var rows = body.GetProperty("rows").EnumerateArray().ToList();
        RowOf(rows, empty).GetProperty("orders").GetDecimal().Should().Be(0m);
        rows.Select(r => r.GetProperty("tenant").GetString()).Should().NotContain(suspended);
        rows.Select(r => r.GetProperty("tenant").GetString()).Should().Contain(a);
    }

    // ---- what the caller may read in each tenant --------------------------------------------

    [Fact]
    public async Task A_field_the_caller_may_read_in_one_tenant_and_not_in_another_is_judged_in_each()
    {
        var account = await AccountAsync();
        var type = await SharedTypeAsync(account);
        var a = await TenantAsync(account.Id);
        var b = await TenantAsync(account.Id);
        var c = await TenantAsync(account.Id);
        await SeedAsync(a, type, ("A", 10m), ("B", 5m));
        await SeedAsync(b, type, ("A", 3m));
        await SeedAsync(c, type, ("A", 9m));

        // In a the caller holds view_sensitive, in b a role that reads the type without it, in c nothing.
        var manager = await ManagerWithTenantRolesAsync(account.Id, type, (a, [SystemCapabilities.ViewSensitive]), (b, []));

        var secret = await RunAsync(manager, account.Slug, new
        {
            contentType = type, measures = new object[] { new { fn = "sum", field = "Secret", @as = "secret" } },
        });
        var plain = await RunAsync(manager, account.Slug, new { contentType = type, measures = SumAndCount });

        secret.Status.Should().Be(HttpStatusCode.OK, secret.Body.ToString());
        var tenants = secret.Body.GetProperty("tenants").EnumerateArray().ToList();
        Tenant(tenants, a).GetProperty("status").GetString().Should().Be("ok");
        Tenant(tenants, b).GetProperty("status").GetString().Should().Be("refused");
        Tenant(tenants, b).GetProperty("reason").GetString().Should().Contain("Secret");
        Tenant(tenants, c).GetProperty("status").GetString().Should().Be("skipped");
        Tenant(tenants, c).GetProperty("reason").GetString().Should().Contain("no role");
        secret.Body.GetProperty("complete").GetBoolean().Should().BeFalse();
        secret.Body.GetProperty("totals").GetProperty("secret").GetDecimal().Should().Be(14m, "only a's two rows of 7, where all four would be 28");
        secret.Body.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("tenant").GetString())
            .Should().BeEquivalentTo([a]);

        plain.Status.Should().Be(HttpStatusCode.OK, plain.Body.ToString());
        plain.Body.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(18m,
            "the control: a field both roles read runs in a and b, and c still reads nothing");
        Tenant(plain.Body.GetProperty("tenants").EnumerateArray().ToList(), b).GetProperty("status").GetString().Should().Be("ok");
    }

    [Fact]
    public async Task A_spec_every_tenant_refuses_the_same_way_is_a_400_with_the_reason()
    {
        var (account, type, _, _, _) = await ThreeTenantsAsync(("A", 10m));
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var (status, body) = await RunAsync(admin, account.Slug, new
        {
            contentType = type, measures = new object[] { new { fn = "median", field = "Total", @as = "m" } },
        });

        status.Should().Be(HttpStatusCode.BadRequest);
        body.ToString().Should().Contain("median");
    }

    // ---- the bounds -------------------------------------------------------------------------

    [Fact]
    public async Task An_account_with_more_tenants_than_the_bound_asks_for_the_tenants_to_read_by_name()
    {
        var account = await AccountAsync();
        var type = await SharedTypeAsync(account);
        var handles = new List<string>();
        for (var i = 0; i <= AccountAggregateRunner.MaxTenants; i++)
            handles.Add(await TenantAsync(account.Id));
        await SeedAsync(handles[0], type, ("A", 10m));
        await SeedAsync(handles[1], type, ("A", 20m));
        var stranger = await TenantAsync((await AccountAsync()).Id);
        await SeedAsync(stranger, type, ("A", 700m));
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var refused = await RunAsync(admin, account.Slug, new { contentType = type, measures = SumAndCount });
        var named = await RunAsync(admin, account.Slug, new
        {
            contentType = type, measures = SumAndCount, tenants = new[] { handles[0], handles[1], stranger },
        });

        refused.Status.Should().Be(HttpStatusCode.BadRequest);
        refused.Body.ToString().Should().Contain($"{AccountAggregateRunner.MaxTenants + 1} tenants")
            .And.Contain($"at most {AccountAggregateRunner.MaxTenants}")
            .And.Contain("tenants");

        named.Status.Should().Be(HttpStatusCode.OK, named.Body.ToString());
        named.Body.GetProperty("totals").GetProperty("total").GetDecimal().Should().Be(30m);
        var listed = named.Body.GetProperty("tenants").EnumerateArray().ToList();
        listed.Should().HaveCount(3);
        Tenant(listed, stranger).GetProperty("status").GetString().Should().Be("skipped",
            "a tenant of another account is not read, however it is named");
        Tenant(listed, stranger).GetProperty("reason").GetString().Should().Contain("not a tenant of the account");
        named.Body.GetProperty("maxTenants").GetInt32().Should().Be(AccountAggregateRunner.MaxTenants);
    }

    [Fact]
    public async Task A_tenant_with_more_groups_than_the_row_bound_keeps_its_totals_and_says_how_many_rows_it_left_out()
    {
        var account = await AccountAsync();
        var type = await SharedTypeAsync(account);
        var big = await TenantAsync(account.Id);
        var groups = AccountAggregateRunner.MaxRowsPerTenant + 1;
        await SeedAsync(big, type, Enumerable.Range(0, groups).Select(i => ($"c{i:D4}", 1m)).ToArray());
        var admin = await _fixture.CreateClientAsync("SuperAdmin");

        var (status, body) = await RunAsync(admin, account.Slug, new
        {
            contentType = type, groupBy = new[] { new { field = "Customer" } }, measures = SumAndCount,
        });

        status.Should().Be(HttpStatusCode.OK, body.ToString());
        body.GetProperty("rows").GetArrayLength().Should().Be(AccountAggregateRunner.MaxRowsPerTenant);
        var tenant = body.GetProperty("tenants").EnumerateArray().Single();
        tenant.GetProperty("groups").GetInt32().Should().Be(groups);
        tenant.GetProperty("rowsOmitted").GetInt32().Should().Be(1);
        body.GetProperty("totals").GetProperty("orders").GetDecimal().Should().Be(groups, "the totals cover the row left out");
        body.GetProperty("maxRowsPerTenant").GetInt32().Should().Be(AccountAggregateRunner.MaxRowsPerTenant);
    }

    [Fact]
    public async Task A_tenants_own_saved_aggregate_reads_the_accounts_type_in_that_tenant_only()
    {
        var (_, type, a, b, _) = await ThreeTenantsAsync(("A", 10m), ("B", 5m));
        await SeedAsync(b, type, ("A", 500m));
        var member = await TenantSuperAdminAsync(a);
        var slug = "agg" + Guid.NewGuid().ToString("n")[..10];

        var saved = await member.PostAsJsonAsync("/api/queries", new
        {
            name = "Totals", slug, contentType = type, filters = Array.Empty<object>(), fields = Array.Empty<string>(),
            limit = 100, measures = SumAndCount,
        }, Ct);
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync(Ct));
        var run = await member.PostAsJsonAsync($"/api/queries/{slug}/run", new { }, Ct);

        run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync(Ct));
        var totals = (await run.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("totals");
        totals.GetProperty("total").GetDecimal().Should().Be(15m, "tenant a's rows only, where b's 500 would make 515");
        totals.GetProperty("orders").GetDecimal().Should().Be(2m);
    }

    // ---- with the database enforcing the tenant filter --------------------------------------

    private static readonly SemaphoreSlim EnforcedGate = new(1, 1);

    /// <summary>One host on an enforcing database for the class, built on first use and never started.</summary>
    private static WebApplication? _enforcedHost;

    private async Task<WebApplication> EnforcedHostAsync()
    {
        await EnforcedGate.WaitAsync(Ct);
        try
        {
            return _enforcedHost ??= await EnforcedDatabaseHost.BuildAsync(
                _fixture.ConnectionString, Ct, modules => modules.Discover = false);
        }
        finally
        {
            EnforcedGate.Release();
        }
    }

    [Fact]
    public async Task With_database_enforcement_on_each_tenant_is_read_in_its_own_session_and_the_totals_still_add_up()
    {
        var host = await EnforcedHostAsync();
        host.Services.GetRequiredService<IConfiguration>()[DatabaseTenancy.EnabledKey].Should().Be("true");
        var store = host.Services.GetRequiredService<IDocumentStore>();

        var accountId = Guid.NewGuid();
        var type = Unique("rls");
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = Unique("rls-role"), IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        };
        var user = new User { Id = Guid.NewGuid(), Username = Unique("rls-user"), Email = $"{Unique("rls")}@example.com", RoleIds = [role.Id] };
        var slugs = new[] { Unique("rls-a"), Unique("rls-b"), Unique("rls-c") };
        await using (var platform = store.LightweightSession())
        {
            platform.Store(new TenantAccount { Id = accountId, Slug = Unique("rls-ac"), Name = "rls" });
            platform.Store(role);
            platform.Store(user);
            foreach (var slug in slugs)
                platform.Store(new barakoCMS.Models.Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, AccountId = accountId });
            platform.Store(new AccountContentType { Id = Guid.NewGuid(), AccountId = accountId, Name = type, Definition = OrderType(type) });
            await platform.SaveChangesAsync(Ct);
        }

        var amounts = new[] { new[] { 10m, 5m }, new[] { 20m }, new[] { 1m, 2m, 3m } };
        for (var i = 0; i < slugs.Length; i++)
        {
            await using var session = store.LightweightSession(slugs[i]);
            foreach (var amount in amounts[i])
                session.Store(Order(type, "A", amount));
            await session.SaveChangesAsync(Ct);
        }

        // The control: this host enforces. A bare connection sets no tenant and is refused by the policy.
        await using (var bare = store.Storage.Database.CreateConnection())
        {
            await bare.OpenAsync(Ct);
            await using var command = bare.CreateCommand();
            command.CommandText = "select count(*) from public.mt_doc_contents";
            var reading = async () => await command.ExecuteScalarAsync(Ct);
            (await reading.Should().ThrowAsync<Npgsql.PostgresException>("the policy reads app.tenant_id, which a bare connection never sets"))
                .Which.SqlState.Should().Be(Npgsql.PostgresErrorCodes.UndefinedObject);
        }

        await using (var own = store.QuerySession(slugs[1]))
            (await own.Query<Content>().CountAsync(c => c.ContentType == type, Ct)).Should().Be(1, "a tenant's session sees its own row and not the other tenants'");

        var caller = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", user.Id.ToString())], "test"));
        var spec = new QueryDefinition
        {
            ContentType = type,
            Measures = [new QueryMeasure { Fn = "sum", Field = "Total", As = "total" }, new QueryMeasure { Fn = "count", As = "orders" }],
        };

        var outcome = await new AccountAggregateRunner(host.Services).RunAsync(
            spec, null, null, slugs.Select(s => new AggregateTarget(s, null)).ToList(), caller, Ct);

        outcome.Tenants.Should().HaveCount(3);
        outcome.Tenants.Should().OnlyContain(t => t.Status == "ok", string.Join("; ", outcome.Tenants.Select(t => t.Reason)));
        outcome.Complete.Should().BeTrue();
        outcome.Totals["total"].Should().Be(41m);
        outcome.Totals["orders"].Should().Be(6m);
        outcome.Rows.Should().HaveCount(3);
        outcome.Rows.Single(r => r.Tenant == slugs[0]).Values["total"].Should().Be(15m);
        outcome.Rows.Single(r => r.Tenant == slugs[1]).Values["total"].Should().Be(20m);
        outcome.Rows.Single(r => r.Tenant == slugs[2]).Values["total"].Should().Be(6m);
    }

    // ---- helpers ----------------------------------------------------------------------------

    private async Task StoreAsync(params object[] documents)
    {
        using var scope = _fixture.Services.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        foreach (var document in documents) session.Store(document);
        await session.SaveChangesAsync(Ct);
    }

    private async Task<TenantAccount> AccountAsync()
    {
        var slug = Unique("ac");
        var account = new TenantAccount { Id = Guid.NewGuid(), Slug = slug, Name = slug };
        await StoreAsync(account);
        return account;
    }

    private async Task<string> TenantAsync(Guid accountId, TenantStatus status = TenantStatus.Active)
    {
        var slug = Unique("tn");
        await StoreAsync(new barakoCMS.Models.Tenant { Id = Guid.NewGuid(), Slug = slug, Name = slug, AccountId = accountId, Status = status });
        return slug;
    }

    /// <summary>An account-owned type with a plain number and a Sensitive one, and the type's name.</summary>
    private async Task<string> SharedTypeAsync(TenantAccount account)
    {
        var name = Unique("agg");
        await StoreAsync(new AccountContentType { Id = Guid.NewGuid(), AccountId = account.Id, Name = name, Definition = OrderType(name) });
        return name;
    }

    private async Task<(TenantAccount Account, string Type, string A, string B, string C)> ThreeTenantsAsync(
        params (string Customer, decimal Total)[] inFirst)
    {
        var account = await AccountAsync();
        var type = await SharedTypeAsync(account);
        var a = await TenantAsync(account.Id);
        var b = await TenantAsync(account.Id);
        var c = await TenantAsync(account.Id);
        await SeedAsync(a, type, inFirst);
        return (account, type, a, b, c);
    }

    private Task SeedAsync(string tenant, string type, params (string Customer, decimal Total)[] rows) =>
        StoreInTenantAsync(tenant, rows.Select(r => (object)Order(type, r.Customer, r.Total)).ToArray());

    private async Task StoreInTenantAsync(string tenant, params object[] documents)
    {
        using var scope = _fixture.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IDocumentStore>();
        await using var session = store.LightweightSession(tenant);
        foreach (var document in documents)
        {
            switch (document)
            {
                case ContentTypeDefinition definition: session.Store(definition); break;
                case Content content: session.Store(content); break;
                default: throw new ArgumentException($"Cannot store a {document.GetType().Name}.");
            }
        }

        await session.SaveChangesAsync(Ct);
    }

    private static ContentTypeDefinition OrderType(string name) => new()
    {
        Id = Guid.NewGuid(), Name = name, DisplayName = name,
        Fields =
        [
            new FieldDefinition { Name = "Customer", Type = "string" },
            new FieldDefinition { Name = "Total", Type = "decimal" },
            new FieldDefinition { Name = "Secret", Type = "decimal", Sensitivity = SensitivityLevel.Sensitive },
        ],
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static Content Order(string type, string customer, decimal total) => new()
    {
        Id = Guid.NewGuid(), ContentType = type, Status = ContentStatus.Published,
        Data = new Dictionary<string, object> { ["Customer"] = customer, ["Total"] = total, ["Secret"] = 7m },
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private HttpClient Bearer(string token)
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    /// <summary>A manager of the account whose platform role reads the type in every tenant.</summary>
    private async Task<HttpClient> ReaderManagerAsync(Guid accountId, string type)
    {
        var role = new Role
        {
            Id = Guid.NewGuid(), Name = Unique("rd"), IsPlatform = true,
            Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
        };
        var userId = Guid.NewGuid();
        await StoreAsync(
            role,
            new User { Id = userId, Username = $"am-{userId:N}"[..14], Email = $"am-{userId:N}@example.com", RoleIds = [role.Id] },
            new TenantAccountManager { Id = Guid.NewGuid(), AccountId = accountId, UserId = userId });
        return Bearer(_fixture.CreateToken(roles: [$"Account Manager {userId:N}"], userId: userId.ToString()));
    }

    /// <summary>
    /// A manager of the account who holds no platform role, and a role of their own in each tenant named,
    /// through a membership: one that reads the type, with the capabilities given.
    /// </summary>
    private async Task<HttpClient> ManagerWithTenantRolesAsync(
        Guid accountId, string type, params (string Tenant, string[] Capabilities)[] tenants)
    {
        var userId = Guid.NewGuid();
        var documents = new List<object>
        {
            new User { Id = userId, Username = $"am-{userId:N}"[..14], Email = $"am-{userId:N}@example.com", RoleIds = [] },
            new TenantAccountManager { Id = Guid.NewGuid(), AccountId = accountId, UserId = userId },
        };
        foreach (var (tenant, capabilities) in tenants)
        {
            var role = new Role
            {
                Id = Guid.NewGuid(), Name = Unique("tr"), TenantSlug = tenant, IsPlatform = false,
                SystemCapabilities = [.. capabilities],
                Permissions = [new ContentTypePermission { ContentTypeSlug = type, Read = new PermissionRule { Enabled = true } }],
            };
            documents.Add(role);
            documents.Add(new Membership
            {
                Id = Guid.NewGuid(), UserId = userId, TenantSlug = tenant,
                Status = MembershipStatus.Active, RoleIds = [role.Id],
            });
        }

        await StoreAsync([.. documents]);
        return Bearer(_fixture.CreateToken(roles: [$"Account Manager {userId:N}"], userId: userId.ToString()));
    }

    /// <summary>A user who holds Admin in one tenant through a membership and manages no account.</summary>
    private async Task<HttpClient> TenantAdminAsync(string slug)
    {
        var id = Guid.NewGuid();
        var username = Unique("u");
        await StoreAsync(
            new User { Id = id, Username = username, Email = $"{Unique("m")}@example.com" },
            new Membership
            {
                Id = Guid.NewGuid(), UserId = id, TenantSlug = slug,
                Status = MembershipStatus.Active, RoleIds = [SystemRoles.AdminRoleId],
            });

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            _fixture.CreateToken(
                roles: ["Admin"],
                userId: id.ToString(),
                additionalClaims: new Dictionary<string, string> { ["tenant"] = slug, ["Username"] = username }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    /// <summary>A user who holds SuperAdmin in one tenant through a membership.</summary>
    private async Task<HttpClient> TenantSuperAdminAsync(string slug)
    {
        var id = Guid.NewGuid();
        var username = Unique("u");
        await StoreAsync(
            new User { Id = id, Username = username, Email = $"{Unique("m")}@example.com", RoleIds = [SystemRoles.SuperAdminRoleId] },
            new Membership
            {
                Id = Guid.NewGuid(), UserId = id, TenantSlug = slug,
                Status = MembershipStatus.Active, RoleIds = [SystemRoles.SuperAdminRoleId],
            });

        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            _fixture.CreateToken(
                roles: ["SuperAdmin"],
                userId: id.ToString(),
                additionalClaims: new Dictionary<string, string> { ["tenant"] = slug, ["Username"] = username }));
        client.DefaultRequestHeaders.Add("X-Tenant", slug);
        client.DefaultRequestHeaders.Add(TestRemoteIpFilter.Header, NextIp());
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> RunAsync(HttpClient client, string account, object body)
    {
        var res = await client.PostAsJsonAsync($"/api/accounts/{account}/aggregate", body, Ct);
        var text = await res.Content.ReadAsStringAsync(Ct);
        return (res.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    private static JsonElement Tenant(List<JsonElement> tenants, string handle) =>
        tenants.Single(t => t.GetProperty("tenant").GetString() == handle);

    private static JsonElement RowOf(List<JsonElement> rows, string handle) =>
        rows.Single(r => r.GetProperty("tenant").GetString() == handle).GetProperty("values");

    private static JsonElement Cell(List<JsonElement> rows, string handle, string customer) =>
        rows.Single(r => r.GetProperty("tenant").GetString() == handle
                      && r.GetProperty("values").GetProperty("Customer").GetString() == customer).GetProperty("values");
}
