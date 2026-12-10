using barakoCMS.Extensions;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// A host on a database of its own, owned by a <c>NOSUPERUSER</c> role with
/// <see cref="DatabaseTenancy.EnabledKey"/> on, so Postgres really enforces the tenant filter. The
/// shared fixture connects as the container's superuser, which row level security never binds.
/// </summary>
/// <remarks>The host is never started, so no hosted service polls the database behind a test's back.</remarks>
internal static class EnforcedDatabaseHost
{
    public static async Task<WebApplication> BuildAsync(
        string adminConnectionString, CancellationToken ct,
        Action<BarakoModuleBuilder> modules, Action<IServiceCollection>? services = null,
        IReadOnlyDictionary<string, string?>? settings = null)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var role = "barako_rls_" + id;
        var database = "barako_rls_" + id;
        var password = Guid.NewGuid().ToString("N");

        // The same powers scripts/db-app-role.sql leaves (migrations/tenancy/001-app-role.sql includes
        // it, and DbAppRoleScriptTests runs it): a NOSUPERUSER login that owns what the application
        // uses. This test gets there by making the role own the whole database, which is the shortcut
        // to owning every table Marten then creates in it. Identifiers are generated here, and DDL takes no parameters.
        await using (var admin = new NpgsqlConnection(adminConnectionString))
        {
            await admin.OpenAsync(ct);

            await using var createRole = new NpgsqlCommand(
                $"CREATE ROLE \"{role}\" LOGIN PASSWORD '{password}' NOSUPERUSER NOCREATEDB NOCREATEROLE", admin);
            await createRole.ExecuteNonQueryAsync(ct);

            await using var createDatabase = new NpgsqlCommand($"CREATE DATABASE \"{database}\" OWNER \"{role}\"", admin);
            await createDatabase.ExecuteNonQueryAsync(ct);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(adminConnectionString)
        {
            Database = database,
            Username = role,
            Password = password,
        }.ConnectionString;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connectionString,
            ["DATABASE_URL"] = string.Empty,
            ["JWT:Key"] = IntegrationTestFixture.JwtKey,
            ["JWT:Issuer"] = "BarakoTest",
            ["JWT:Audience"] = "BarakoClient",
            ["Connectors:Key"] = "test-connectors-key-that-is-its-own-and-long-enough",
            ["Seed:DemoContent"] = "false",
            [DatabaseTenancy.EnabledKey] = "true",
        });
        if (settings is not null)
        {
            builder.Configuration.AddInMemoryCollection(settings);
        }

        builder.Services.AddBarakoCMS(builder.Configuration, modules);
        builder.Services.AddFastEndpoints(o =>
        {
            o.DisableAutoDiscovery = true;
            o.Assemblies = [typeof(barakoCMS.Data.DataSeeder).Assembly];
        });
        services?.Invoke(builder.Services);

        var app = builder.Build();

        // Runs DatabaseTenancy.AssertUsableAsync first, so a connection row level security does not
        // bind refuses here rather than letting every test below pass on nothing.
        await app.ApplyMartenSchemaAsync();

        return app;
    }
}
