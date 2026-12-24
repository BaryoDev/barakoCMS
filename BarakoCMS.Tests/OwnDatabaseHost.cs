using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Multitenancy;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// A host on a database of its own with database enforcement off, so the registry holds only the tenants
/// a test put there. In Multi mode unless the test asks for another.
/// </summary>
/// <remarks>The host is never started, so no hosted service polls the database behind a test's back.</remarks>
internal static class OwnDatabaseHost
{
    public static async Task<WebApplication> BuildAsync(
        string adminConnectionString, CancellationToken ct, TenancyMode mode = TenancyMode.Multi)
    {
        var database = "barako_own_" + Guid.NewGuid().ToString("N")[..12];

        await using (var admin = new NpgsqlConnection(adminConnectionString))
        {
            await admin.OpenAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", admin);
            await create.ExecuteNonQueryAsync(ct);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] =
                new NpgsqlConnectionStringBuilder(adminConnectionString) { Database = database }.ConnectionString,
            ["DATABASE_URL"] = string.Empty,
            ["JWT:Key"] = IntegrationTestFixture.JwtKey,
            ["JWT:Issuer"] = "BarakoTest",
            ["JWT:Audience"] = "BarakoClient",
            ["Connectors:Key"] = "test-connectors-key-that-is-its-own-and-long-enough",
            ["Seed:DemoContent"] = "false",
            [TenancyOptions.ModeKey] = mode.ToString(),
        });

        builder.Services.AddBarakoCMS(builder.Configuration, modules => modules.Discover = false);
        builder.Services.AddFastEndpoints(o =>
        {
            o.DisableAutoDiscovery = true;
            o.Assemblies = [typeof(barakoCMS.Data.DataSeeder).Assembly];
        });

        var app = builder.Build();
        await app.ApplyMartenSchemaAsync();
        return app;
    }
}
