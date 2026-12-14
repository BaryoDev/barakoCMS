using Marten;
using Marten.Services;
using Npgsql;

namespace barakoCMS.Features.Tenants.Imports;

/// <summary>
/// The logger of an import chunk's session. Marten writes a failed statement to the log with the exception the database
/// raised, and for a value it refuses (a <c>\u0000</c> in a string, say) that exception names the JSON around it. The line is
/// archive text, so the chunk's session logs nothing: the runner logs its own fixed sentence for the failure.
/// </summary>
internal sealed class TenantImportQuietLogger : IMartenSessionLogger
{
    public static readonly TenantImportQuietLogger Instance = new();

    public void LogSuccess(NpgsqlCommand command)
    {
    }

    public void LogFailure(NpgsqlCommand command, Exception ex)
    {
    }

    public void LogSuccess(NpgsqlBatch batch)
    {
    }

    public void LogFailure(NpgsqlBatch batch, Exception ex)
    {
    }

    public void LogFailure(Exception ex, string message)
    {
    }

    public void RecordSavedChanges(IDocumentSession session, IChangeSet commit)
    {
    }

    public void OnBeforeExecute(NpgsqlCommand command)
    {
    }

    public void OnBeforeExecute(NpgsqlBatch batch)
    {
    }
}
