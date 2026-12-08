using Marten;
using Serilog;

namespace barakoCMS.Infrastructure.Services;

/// <summary>
/// Writes a <c>Status</c> onto every tenant document that has none, from its <c>IsActive</c> flag:
/// false is Suspended, anything else is Active.
/// </summary>
/// <remarks>
/// Releases before 5.0.0 stored a tenant as on or off and nothing else. The model no longer has that
/// flag, so a document that still has only it would read as Active, and a suspended tenant would be
/// served again. The upgrade file <c>migrations/5.0.0/tenant-status.sql</c> makes the same change
/// but is run by an operator, so this runs on every start and does not depend on it. A document that
/// has a Status is left alone, which is also why a second run changes nothing. A one-statement
/// update of the one field, not a load and store, so a tenant another node changed a moment ago keeps
/// what that node wrote.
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
