namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// A partial index over the entries that have a schedule time. The scheduled publishing check reads
/// it, so a check with nothing scheduled costs one index probe at any table size.
/// </summary>
/// <remarks>
/// The planner uses it for the query the check sends, because each arm of that query asks for one of
/// these times to be present. A new arm with a time of its own has to be added here and in the
/// upgrade file, or the planner can no longer use the index for the query.
///
/// It holds every entry with a time, due or not, so a check also reads the ones still waiting.
/// </remarks>
internal static class ScheduledEntryIndex
{
    public const string Name = "mt_doc_contents_idx_scheduled";

    /// <summary>migrations/6.0.0/content-schedule-index.sql builds the same for public.</summary>
    public static string CreateSql(string schema) =>
        $"CREATE INDEX IF NOT EXISTS {Name} ON {SlugKey.TableName(schema)} (tenant_id, id) "
        + "WHERE (data ->> 'ScheduledPublishAt') IS NOT NULL "
        + "OR (data ->> 'ScheduledUnpublishAt') IS NOT NULL "
        + "OR (data ->> 'ScheduledSensitivityAt') IS NOT NULL;";

    public static string DropSql(string schema) => $"DROP INDEX IF EXISTS {schema}.{Name};";
}
