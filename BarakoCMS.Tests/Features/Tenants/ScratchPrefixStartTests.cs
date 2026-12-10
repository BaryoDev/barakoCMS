using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Multitenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// A host that starts on a database whose registry holds a tenant with the reserved prefix stops at the schema
/// step, and the error an operator reads names the tenant.
/// </summary>
/// <remarks>
/// The host is built on a database of its own and started twice, as <see cref="TenantStatusStartTests"/> does: the
/// first start makes the tables, the row is stored the way a 5.x release allowed it, and the second start is the
/// one under test.
/// </remarks>
[Collection("Integration1")]
public sealed class ScratchPrefixStartTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Applying_the_schema_stops_at_a_stored_tenant_with_the_prefix_and_passes_once_it_is_gone()
    {
        var database = $"scratch_start_{Guid.NewGuid():N}"[..30];
        await ExecuteAsync($"CREATE DATABASE {database}", fixture.ConnectionString);
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
            await using (var first = BuildHost(connectionString))
            {
                await first.ApplyMartenSchemaAsync();
            }

            var id = Guid.NewGuid();
            await ExecuteAsync(
                "insert into public.mt_doc_tenants (id, data) values "
              + $"('{id}', '{{\"Id\": \"{id}\", \"Slug\": \"cfgtest-old-club\", \"Name\": \"Old\", \"Status\": 0}}'::jsonb)",
                connectionString);

            await using (var refused = BuildHost(connectionString))
            {
                var act = async () => await refused.ApplyMartenSchemaAsync();

                var thrown = (await act.Should().ThrowAsync<Exception>()).Which;
                thrown.ToString().Should().Contain("'cfgtest-old-club'").And.Contain("docs/upgrading-to-6.0.md");
            }

            await ExecuteAsync($"delete from public.mt_doc_tenants where id = '{id}'", connectionString);
            await using var accepted = BuildHost(connectionString);
            await accepted.ApplyMartenSchemaAsync();
        }
        finally
        {
            await ExecuteAsync($"DROP DATABASE IF EXISTS {database} WITH (FORCE)", fixture.ConnectionString);
        }
    }

    private static WebApplication BuildHost(string connectionString)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["DATABASE_URL"] = string.Empty,
            ["JWT:Key"] = IntegrationTestFixture.JwtKey,
            ["JWT:Issuer"] = "BarakoTest",
            ["JWT:Audience"] = "BarakoClient",
            ["InitialAdmin:Username"] = "admin",
            ["InitialAdmin:Password"] = $"Test-{Guid.NewGuid():N}!",
            ["Seed:DemoContent"] = "false",
        });
        builder.Services.AddBarakoCMS(builder.Configuration);
        return builder.Build();
    }

    private static async Task ExecuteAsync(string sql, string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
