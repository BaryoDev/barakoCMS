using System.Text.Json;
using barakoCMS.Extensions;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace BarakoCMS.Tests.Features.Tenants;

/// <summary>
/// Applying the schema when a host starts writes a Status onto a tenant document that has none, so
/// the stored rows say what the model reads.
/// </summary>
/// <remarks>
/// The host is built on a database of its own, and started twice: the first start makes the
/// tables, the row is stored the way a 4.x release left it, and the second start is the one
/// under test. In an integration collection and on the fixture's JWT key for the reason
/// <see cref="EnabledModuleEndpointTests"/> gives.
/// </remarks>
[Collection("Integration1")]
public sealed class TenantStatusStartTests(IntegrationTestFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Applying_the_schema_writes_Status_onto_a_tenant_document_that_has_only_the_old_flag()
    {
        var database = $"tenant_start_{Guid.NewGuid():N}"[..30];
        await ExecuteAsync($"CREATE DATABASE {database}", fixture.ConnectionString);
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = database }.ConnectionString;
            await using (var first = BuildHost(connectionString))
            {
                await first.ApplyMartenSchemaAsync();
            }

            var inactive = Guid.NewGuid();
            var active = Guid.NewGuid();
            await ExecuteAsync(
                "insert into public.mt_doc_tenants (id, data) values "
              + $"('{inactive}', '{{\"Id\": \"{inactive}\", \"Slug\": \"old-off\", \"Name\": \"Off\", \"IsActive\": false}}'::jsonb), "
              + $"('{active}', '{{\"Id\": \"{active}\", \"Slug\": \"old-on\", \"Name\": \"On\", \"IsActive\": true}}'::jsonb)",
                connectionString);
            (await StoredAsync(connectionString, inactive)).TryGetProperty("Status", out _).Should().BeFalse("the control: the row has no Status");

            await using (var second = BuildHost(connectionString))
            {
                await second.ApplyMartenSchemaAsync();
            }

            (await StoredAsync(connectionString, inactive)).GetProperty("Status").GetInt32().Should().Be(1);
            (await StoredAsync(connectionString, active)).GetProperty("Status").GetInt32().Should().Be(0);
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

    private static async Task<JsonElement> StoredAsync(string connectionString, Guid id)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("select data::text from public.mt_doc_tenants where id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return JsonDocument.Parse((string)(await command.ExecuteScalarAsync(Ct))!).RootElement.Clone();
    }
}
