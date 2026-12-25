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
    public static async Task<IReadOnlyDictionary<Guid, Content>> LoadAsync(IDocumentSession session, Guid[] ids, CancellationToken ct) =>
        (await WhereAsync(session, "d.id = ANY(?)", [ids], ct)).ToDictionary(e => e.Id);

    /// <summary>The entries of a type that meet a condition on <c>d</c>, which holds no value of its own.</summary>
    public static Task<IReadOnlyList<Content>> HoldingAnyAsync(IDocumentSession session, string type, string condition, IReadOnlyList<object> values, CancellationToken ct) =>
        WhereAsync(session, $"d.data ->> 'ContentType' = ? and ({condition})", [type, .. values], ct);

    private static async Task<IReadOnlyList<Content>> WhereAsync(IDocumentSession session, string condition, IReadOnlyList<object> values, CancellationToken ct)
    {
        // Written out, so nothing adds the tenant for us.
        var options = session.DocumentStore.Options;
        var found = await session.QueryAsync<string>(
            $"select d.data::text from {options.DatabaseSchemaName}.mt_doc_contents d where d.tenant_id = ? and {condition}", ct, [session.TenantId, .. values]);
        var serializer = options.Serializer();
        return [.. found.Select(json => serializer.FromJson<Content>(new MemoryStream(Encoding.UTF8.GetBytes(json))))];
    }
}
