using barakoCMS.Infrastructure.Schema;
using barakoCMS.Models;
using Marten;
using Npgsql;
using ContentDoc = barakoCMS.Models.Content;

namespace barakoCMS.Features.Public;

/// <summary>
/// The statement a plain public list is read with on a database that has <see cref="ListColumns"/>: one
/// page and the exact total. A plain list has no filter, sort, near or changedSince. With
/// <see cref="ListTotals"/> the total is read from the stored rows, and counted here without them.
/// </summary>
/// <remarks>
/// Every condition is an equality on a plain column, so it can be an index condition with row level
/// security on. The total and the page share those conditions and one snapshot, and the total is on
/// every row, so a page past the end needs no second statement. Marten adds no tenant condition to a raw
/// statement, so each read of a table carries its own. The columns decide which entries match, and
/// <see cref="PublicDelivery.ToPublic"/> still checks each entry it is handed.
/// </remarks>
internal static class PublicListSql
{
    public static async Task<(IReadOnlyList<ContentDoc> Page, int Total)> ReadAsync(
        IQuerySession session, string type, bool member, int skip, int take, CancellationToken ct)
    {
        var options = session.DocumentStore.Options;
        await using var command = new NpgsqlCommand(
            Statement(options.DatabaseSchemaName, member, ListTotals.IsReady(session.DocumentStore)));
        command.Parameters.Add(new NpgsqlParameter { Value = session.TenantId });
        command.Parameters.Add(new NpgsqlParameter { Value = type });
        command.Parameters.Add(new NpgsqlParameter { Value = skip });
        command.Parameters.Add(new NpgsqlParameter { Value = take });

        // Through the session, which opens the connection the way it does for its own queries and so
        // sets the tenant that row level security reads.
        await using var reader = await session.ExecuteReaderAsync(command, ct);
        var serializer = options.Serializer();
        var page = new List<ContentDoc>();
        var total = 0;
        while (await reader.ReadAsync(ct))
        {
            total = (int)reader.GetInt64(2);
            // A page with no entries is one row that carries only the total.
            if (!await reader.IsDBNullAsync(1, ct))
            {
                page.Add(await serializer.FromJsonAsync<ContentDoc>(reader, 1, ct));
            }
        }

        return (page, total);
    }

    /// <summary>
    /// The published entries of one type this audience is served, as conditions on the list columns.
    /// <paramref name="type"/> is the placeholder of the type's parameter.
    /// </summary>
    public static string Published(string type, bool member) =>
        $"list_type = {type} AND list_status = {(int)ContentStatus.Published} AND {Audience(member)}";

    /// <summary>With its own parentheses, so it can be joined to other conditions.</summary>
    private static string Audience(bool member) => member
        ? $"(list_sensitivity = {(int)SensitivityLevel.Public} OR list_sensitivity = {(int)SensitivityLevel.Members})"
        : $"list_sensitivity = {(int)SensitivityLevel.Public}";

    private static string Statement(string schema, bool member, bool storedTotal)
    {
        var table = $"{schema}.mt_doc_contents";
        var audience = Audience(member);
        var matching = $"tenant_id = $1 AND {Published("$2", member)}";
        var page = $"SELECT id, list_created FROM {table} WHERE {matching} ORDER BY list_created DESC, id OFFSET $3 LIMIT $4";

        // The content table has to be named before the totals table. TRUNCATE locks them in that order
        // (the trigger truncates the totals), and a statement that locks them the other way round
        // deadlocks with it. So the page is written first and joined from the right.
        var rows = storedTotal
            ? $"""
                ({page}) p
                RIGHT JOIN (SELECT coalesce(sum(n), 0)::bigint AS total_rows FROM {schema}.{ListTotals.Table}
                    WHERE tenant_id = $1 AND list_type = $2 AND {audience}) t ON true
                """
            : $"""
                (SELECT count(*) AS total_rows FROM {table} WHERE {matching}) t
                LEFT JOIN LATERAL ({page}) p ON true
                """;

        return $"""
            SELECT d.id, d.data, t.total_rows
            FROM {rows}
            LEFT JOIN {table} d ON d.tenant_id = $1 AND d.id = p.id
            ORDER BY p.list_created DESC, p.id
            """;
    }
}
