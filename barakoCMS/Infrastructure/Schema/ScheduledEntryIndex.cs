namespace barakoCMS.Infrastructure.Schema;

/// <summary>
/// A partial index over the entries that hold a schedule time. The scheduled publishing check reads
/// it, so what a check costs grows with the number of those entries and not with the table.
/// With the tenant wall on, the overview's count of due publishes can use it too.
/// </summary>
/// <remarks>
/// The planner uses it for the query the check sends, because each arm of that query asks for one of
/// these times to be present. A new arm with a time of its own has to be added here and in the
/// upgrade file, or the planner can no longer use the index for the query.
///
/// A check reads every entry that holds a time: one still ahead, and one that can no longer apply, such
/// as a publish time left on a Published or Archived entry.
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
