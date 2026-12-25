namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// A partial index over the entries that have no search text. The fill at start reads it, so finding
/// that nothing is missing costs one index probe at any table size.
/// </summary>
/// <remarks>
/// The planner uses it for the condition Marten writes for <c>SearchText == null</c>. That holds with
/// the tenant wall on: the condition is proven by the index predicate, so it is never used as an index
/// condition, which the policy would not allow for an operator that is not leakproof.
/// </remarks>
internal static class MissingSearchTextIndex
{
    public const string Name = "mt_doc_contents_idx_no_search_text";

    /// <summary>migrations/6.0.0/content-missing-search-text-index.sql builds the same for public.</summary>
    public static string CreateSql(string schema) =>
        $"CREATE INDEX IF NOT EXISTS {Name} ON {SlugKey.TableName(schema)} (tenant_id, id) "
        + "WHERE (data ->> 'SearchText') IS NULL;";

    public static string DropSql(string schema) => $"DROP INDEX IF EXISTS {schema}.{Name};";
}
