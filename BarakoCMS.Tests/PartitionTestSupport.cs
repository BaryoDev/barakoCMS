using barakoCMS.Infrastructure.Partitioning;
using barakoCMS.Models;
using JasperFx;
using Marten;
using Npgsql;

namespace BarakoCMS.Tests;

/// <summary>
/// What the partitioning tests share: a store on a scratch database that declares the delivery
/// table the way the host does, a few ways to read the catalog, and a seed.
/// </summary>
internal static class PartitionTestSupport
{
    public const string DeliveryTable = WebhookDeliveryPartitioning.TableName;
    public const string Kept = WebhookDeliveryPartitioning.KeptTableName;
    public const string Stage = "mt_doc_webhook_deliveries_p622";

    public static readonly string[] Tenants = ["*DEFAULT*", "pt-a", "pt-b"];

    /// <summary>
    /// A store on <paramref name="connectionString"/> declaring only the delivery document. Nothing is
    /// created until the caller applies the schema, because a test needs the table in its old shape first.
    /// </summary>
    public static DocumentStore StoreFor(
        string connectionString, bool partitioned, AutoCreate autoCreate = AutoCreate.CreateOrUpdate,
        bool rowLevelSecurity = false) =>
        DocumentStore.For(options =>
        {
            options.Connection(connectionString);
            options.AutoCreateSchemaObjects = autoCreate;
            if (rowLevelSecurity)
            {
                options.UseRowLevelSecurity();
            }

            WebhookDeliveryPartitioning.MapDocument(options, partitioned);
        });

    public static async Task<DocumentStore> AppliedStoreAsync(string connectionString, bool partitioned)
    {
        var store = StoreFor(connectionString, partitioned);
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        return store;
    }

    public static async Task<Guid> SeedAsync(
        IDocumentStore store, string tenant, DateTimeOffset createdAt, string url = "https://partition.test/a", Guid? workflowId = null)
    {
        var delivery = new WebhookDelivery
        {
            Id = Guid.NewGuid(),
            WorkflowId = workflowId ?? Guid.NewGuid(),
            Url = url,
            Event = "Published",
            CreatedAt = createdAt,
        };
        await using var session = store.LightweightSession(tenant);
        session.Store(delivery);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return delivery.Id;
    }

    public static async Task<T> ScalarAsync<T>(string connectionString, string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        var result = await command.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        return result is null or DBNull ? default! : (T)result;
    }

    public static Task ExecuteAsync(string connectionString, string sql) =>
        ScalarAsync<object?>(connectionString, sql);

    /// <summary>The kind PostgreSQL gives a relation: r for an ordinary table, p for a partitioned one, null when there is none.</summary>
    public static Task<string?> KindAsync(string connectionString, string table) =>
        ScalarAsync<string?>(
            connectionString,
            "select relkind::text from pg_class where oid = to_regclass(@name)",
            ("name", "public." + table));

    /// <summary>Every row of a table as one comparable line, in a fixed order.</summary>
    public static async Task<List<string>> RowsAsync(string connectionString, string table)
    {
        var rows = new List<string>();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(
            $"select tenant_id || '|' || id::text || '|' || data::text || '|' || mt_version::text || '|' || mt_dotnet_type from public.{table} order by tenant_id, id",
            connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    public static Task<long> CountAsync(string connectionString, string table) =>
        ScalarAsync<long>(connectionString, $"select count(*) from public.{table}");

    /// <summary>The partition a row sits in, by the row's id.</summary>
    public static Task<string?> PartitionOfAsync(string connectionString, Guid id) =>
        ScalarAsync<string?>(
            connectionString,
            $"select tableoid::regclass::text from public.{DeliveryTable} where id = @id",
            ("id", id));
}
