using barakoCMS.Core.Search;
using barakoCMS.Infrastructure.Schema;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Search;

/// <summary>
/// Signs each entry a session saves, in the same transaction, once a start has found the search tables.
/// It only updates. The triggers add the row, under the entry's tenant, as the entry is written, and
/// Marten runs a queued statement after the session's document writes. The update names the session's
/// tenant, so an entry saved for another tenant keeps an unsigned row until the command signs it.
/// </summary>
internal sealed class SearchSignatureListener : DocumentSessionListenerBase
{
    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        if (!SearchSignatures.IsReady(session.DocumentStore))
        {
            return Task.CompletedTask;
        }

        var changes = session.PendingChanges;
        var entries = changes.InsertsFor<Content>().Concat(changes.UpdatesFor<Content>()).OrderBy(c => c.Id);

        // The last condition leaves the row alone when the save did not change what it was signed from.
        var sql = SearchSignatureFill.SignSql(
                session.DocumentStore.Options.DatabaseSchemaName, "?::bit(8192)", "?::uuid", "?::smallint", "?", "?")
            + " AND (sig_md5 IS DISTINCT FROM ?::uuid OR sig_version IS DISTINCT FROM ?::smallint)";
        foreach (var entry in entries)
        {
            var (sig, md5) = SearchSignatureFill.ValuesFor(entry.SearchText);
            session.QueueSqlCommand(sql,
                sig, md5!, SearchSignature.Version, session.TenantId, entry.Id, md5!, md5!, SearchSignature.Version);
        }

        return Task.CompletedTask;
    }
}
