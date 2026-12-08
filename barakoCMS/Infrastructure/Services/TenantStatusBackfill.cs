using Marten;
using Serilog;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Writes a <c>Status</c> onto every tenant document that has none, from its <c>IsActive</c> flag:
/// false is Suspended, anything else is Active.
/// </summary>
/// <remarks>
/// Makes the stored rows say what <see cref="barakoCMS.Models.Tenant"/> already reads from the flag,
/// so a query by hand finds a Status on every tenant and the flag can stop being read later.
/// Reading does not depend on this. One statement that sets one field, not a load and a store, so a
/// change another node made a moment ago is kept.
/// </remarks>
internal static class TenantStatusBackfill
{
    public static async Task<int> RunAsync(IDocumentStore store, CancellationToken ct = default)
    {
        var table = $"{store.Options.DatabaseSchemaName}.mt_doc_tenants";

        await using var connection = store.Storage.Database.CreateConnection();
        await connection.OpenAsync(ct);

        await using var command = connection.CreateCommand();
        command.CommandText =
            $"update {table} set data = data || jsonb_build_object("
          + "'Status', case when data -> 'IsActive' = 'false'::jsonb then 1 else 0 end) "
          + "where not (data ? 'Status')";
        var written = await command.ExecuteNonQueryAsync(ct);

        if (written > 0)
        {
            Log.Information("Wrote a Status on {Count} tenant document(s) stored before tenants had one", written);
        }

        return written;
    }
}
