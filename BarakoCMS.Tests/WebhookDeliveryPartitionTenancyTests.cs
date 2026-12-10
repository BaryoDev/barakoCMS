using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Models;
using FluentAssertions;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static BarakoCMS.Tests.PartitionTestSupport;

namespace BarakoCMS.Tests;

/// <summary>
/// The partitioned delivery table on a database that enforces the tenant filter: the parent and
/// every partition carry the policy, and a tenant reads only its own deliveries. #622.
/// </summary>
/// <remarks>
/// The host connects as a role that is not a superuser and owns the database, so row level security
/// binds it. Revert to see them red: drop the <c>CopyTenantPolicyToPartitionsSql</c> calls (the partition
/// checks) or the Marten policy statements the swap runs (the moved database checks).
/// </remarks>
[Collection("Integration1")]
public class WebhookDeliveryPartitionTenancyTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string TenantA = "pt-rls-a";
    private const string TenantB = "pt-rls-b";

    private async Task<WebApplication> HostAsync(bool partitioned) =>
        await EnforcedDatabaseHost.BuildAsync(
            fixture.ConnectionString, Ct, modules => modules.Discover = false,
            settings: new Dictionary<string, string?> { [WebhookDeliveryPartitioning.EnabledKey] = partitioned ? "true" : "false" });

    private static async Task<List<long>> ReadAsync(IDocumentStore store, string sql)
    {
        await using var session = store.QuerySession();
        return [.. await session.AdvancedSql.QueryAsync<long>(sql, Ct)];
    }

    private static async Task SeedBothTenantsAsync(IDocumentStore store, DateTimeOffset now)
    {
        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await SeedAsync(store, tenant, now);
            await SeedAsync(store, tenant, now.AddDays(-90));
        }
    }

    private static async Task AssertPolicyEverywhereAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            $"""
            select
              (select relrowsecurity and relforcerowsecurity from pg_class where oid = 'public.{DeliveryTable}'::regclass),
              (select count(*) from pg_policy where polrelid = 'public.{DeliveryTable}'::regclass and polname = 'marten_tenant_isolation'),
              (select count(*) from pg_inherits where inhparent = 'public.{DeliveryTable}'::regclass),
              (select count(*) from pg_inherits i join pg_class c on c.oid = i.inhrelid
                 where i.inhparent = 'public.{DeliveryTable}'::regclass and not c.relrowsecurity),
              (select count(*) from pg_inherits i
                 where i.inhparent = 'public.{DeliveryTable}'::regclass
                   and not exists (select 1 from pg_policy p where p.polrelid = i.inhrelid and p.polname = 'marten_tenant_isolation')),
              (select count(*) from pg_inherits i join pg_class c on c.oid = i.inhrelid
                 where i.inhparent = 'public.{DeliveryTable}'::regclass and not c.relforcerowsecurity)
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        await reader.ReadAsync(Ct);
        reader.GetBoolean(0).Should().BeTrue("the parent keeps enabled and forced row level security");
        reader.GetInt64(1).Should().Be(1, "the parent has the tenant policy once");
        reader.GetInt64(2).Should().BeGreaterThan(1, "the DEFAULT partition and the days");
        reader.GetInt64(3).Should().Be(0, "every partition has row level security enabled");
        reader.GetInt64(4).Should().Be(0, "every partition has the tenant policy");
        reader.GetInt64(5).Should().Be(0, "every partition is forced as the parent is, so the application role is bound too");
    }

    private static async Task AssertIsolationAsync(IDocumentStore store)
    {
        await using (var session = store.QuerySession(TenantA))
        {
            var seen = await session.Query<WebhookDelivery>().ToListAsync(Ct);
            seen.Should().HaveCount(2, "tenant A's two rows, one in a day partition and one in DEFAULT");
        }

        await using (var session = store.QuerySession(TenantB))
        {
            (await session.Query<WebhookDelivery>().CountAsync(Ct)).Should().Be(2);
            var raw = await session.AdvancedSql.QueryAsync<long>($"select count(*) from public.{DeliveryTable}", Ct);
            raw.Single().Should().Be(2, "the database filters by tenant even when the statement does not");
        }

        (await ReadAsync(store, $"select count(*) from public.{DeliveryTable}")).Single().Should().Be(
            0, "the default tenant holds none, and sees no one else's");
    }

    [Fact]
    public async Task A_fresh_partitioned_table_and_every_partition_carry_the_tenant_policy_and_tenants_stay_apart()
    {
        var app = await HostAsync(partitioned: true);
        try
        {
            var store = app.Services.GetRequiredService<IDocumentStore>();
            await SeedBothTenantsAsync(store, DateTimeOffset.UtcNow);

            await using var connection = store.Storage.Database.CreateConnection();
            await connection.OpenAsync(Ct);
            await AssertPolicyEverywhereAsync(connection);
            await AssertIsolationAsync(store);
            await AssertDirectPartitionReadsAreFilteredAsync(connection);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>
    /// A statement that names a partition as the application role is filtered by that partition's own
    /// policy, like any other tenant table: with no tenant set it is refused (the policy reads
    /// <c>app.tenant_id</c>, as <c>TenantPartitionsTests</c> asserts for an ordinary table), and with a
    /// tenant set it shows that tenant's rows and no other's.
    /// </summary>
    private static async Task AssertDirectPartitionReadsAreFilteredAsync(NpgsqlConnection connection)
    {
        var today = WebhookDeliveryPartitioning.WindowName(DeliveryTable, DateOnly.FromDateTime(DateTime.UtcNow));
        var tenants = $"select string_agg(distinct tenant_id, ',') from public.{today}";

        var bare = async () =>
        {
            await using var command = new NpgsqlCommand(tenants, connection);
            await command.ExecuteScalarAsync(Ct);
        };
        (await bare.Should().ThrowAsync<PostgresException>("the partition's policy reads app.tenant_id, and nothing set it"))
            .Which.SqlState.Should().Be(PostgresErrorCodes.UndefinedObject);

        foreach (var tenant in new[] { TenantA, TenantB })
        {
            await using (var set = new NpgsqlCommand("select set_config('app.tenant_id', @tenant, false)", connection))
            {
                set.Parameters.AddWithValue("tenant", tenant);
                await set.ExecuteScalarAsync(Ct);
            }

            await using var read = new NpgsqlCommand(tenants, connection);
            (await read.ExecuteScalarAsync(Ct)).Should().Be(tenant, "only the set tenant's row is shown, and not the other tenant's");
        }
    }

    [Fact]
    public async Task A_database_moved_with_enforcement_on_ends_with_the_same_policy_and_the_same_isolation()
    {
        var app = await HostAsync(partitioned: false);
        try
        {
            var plain = app.Services.GetRequiredService<IDocumentStore>();
            await SeedBothTenantsAsync(plain, DateTimeOffset.UtcNow);
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection")!;
            var output = new StringWriter();
            var move = new WebhookDeliveryMove(
                StoreFor(connectionString, partitioned: true, AutoCreate.CreateOnly, rowLevelSecurity: true),
                _ => Task.FromResult<IReadOnlyList<string>>([Tenants[0], TenantA, TenantB]),
                tenantFilterEnforced: true, output,
                new MoveOptions { BatchSize = 1, PauseBetweenBatches = TimeSpan.Zero, RetryPause = TimeSpan.Zero, SwapLockTimeout = TimeSpan.FromSeconds(10) });

            var exit = await move.RunAsync(MoveMode.Move, Ct);

            exit.Should().Be(0, output.ToString());
            await using var moved = StoreFor(connectionString, partitioned: true, AutoCreate.CreateOnly, rowLevelSecurity: true);
            await using var connection = moved.Storage.Database.CreateConnection();
            await connection.OpenAsync(Ct);
            await AssertPolicyEverywhereAsync(connection);
            await AssertIsolationAsync(moved);
            await AssertDirectPartitionReadsAreFilteredAsync(connection);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task With_enforcement_on_a_tenant_the_command_was_not_told_about_stops_the_swap()
    {
        var app = await HostAsync(partitioned: false);
        try
        {
            var plain = app.Services.GetRequiredService<IDocumentStore>();
            await SeedBothTenantsAsync(plain, DateTimeOffset.UtcNow);
            var connectionString = app.Configuration.GetConnectionString("DefaultConnection")!;
            var output = new StringWriter();
            var move = new WebhookDeliveryMove(
                StoreFor(connectionString, partitioned: true, AutoCreate.CreateOnly, rowLevelSecurity: true),
                _ => Task.FromResult<IReadOnlyList<string>>([Tenants[0], TenantA]),
                tenantFilterEnforced: true, output,
                new MoveOptions { PauseBetweenBatches = TimeSpan.Zero, RetryPause = TimeSpan.Zero, SwapLockTimeout = TimeSpan.FromSeconds(10) });

            var exit = await move.RunAsync(MoveMode.Move, Ct);

            exit.Should().Be(1);
            output.ToString().Should().Contain("Nothing was swapped");
            await using var connection = plain.Storage.Database.CreateConnection();
            await connection.OpenAsync(Ct);
            await using var kind = new NpgsqlCommand(
                $"select relkind::text from pg_class where oid = 'public.{DeliveryTable}'::regclass", connection);
            (await kind.ExecuteScalarAsync(Ct)).Should().Be("r", "the table was left as it was");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
