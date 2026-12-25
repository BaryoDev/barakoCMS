using System.Text;
using barakoCMS.Models;
using Marten;

namespace PhSchool.Module.Loading;

/// <summary>Entries as they are stored at this moment, for a check just before a save.</summary>
/// <remarks>
/// Not <c>LoadAsync</c>, which would replace the version the save is bound to. Not a session of its own either: whoever
/// holds a lock would then wait for a second connection, and those who wait for the lock can have them all.
/// </remarks>
internal static class StoredNow
{
    public static async Task<IReadOnlyDictionary<Guid, Content>> LoadAsync(IDocumentSession session, Guid[] ids, CancellationToken ct)
    {
        var options = session.DocumentStore.Options;
        var found = await session.QueryAsync<string>(
            $"select d.data::text from {options.DatabaseSchemaName}.mt_doc_contents d where d.tenant_id = ? and d.id = ANY(?)", ct, session.TenantId, ids);
        var serializer = options.Serializer();
        return found.Select(json => serializer.FromJson<Content>(new MemoryStream(Encoding.UTF8.GetBytes(json)))).ToDictionary(e => e.Id);
    }
}
