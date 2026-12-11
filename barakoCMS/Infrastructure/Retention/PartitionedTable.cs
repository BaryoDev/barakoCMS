using System.Globalization;
using barakoCMS.Infrastructure.Partitioning;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// A table partitioned by day, with the names the drop is allowed to build. The schema, the table
/// and the column are constants of the caller. A partition name is the table's name, <c>_p</c> and a
/// date as eight digits, made here from a <see cref="DateOnly"/>, and never from a row or a setting.
/// </summary>
/// <param name="Schema">The schema the table is in.</param>
/// <param name="Name">The table's name.</param>
/// <param name="Column">The column the table is partitioned on.</param>
internal sealed record PartitionedTable(string Schema, string Name, string Column)
{
    /// <summary>The partition Marten keeps for rows no day covers. The drop never touches it.</summary>
    public string DefaultName => Name + "_default";

    /// <summary>The table, quoted, for a statement.</summary>
    public string Qualified => Quote(Schema, Name);

    /// <summary>The partition for one day, quoted, for a statement.</summary>
    public string QualifiedWindow(DateOnly day) => Quote(Schema, WebhookDeliveryPartitioning.WindowName(Name, day));

    /// <summary>The DEFAULT partition, quoted, for a statement.</summary>
    public string QualifiedDefault => Quote(Schema, DefaultName);

    /// <summary>The pattern a day partition's name matches, for a catalog query.</summary>
    public string WindowPattern => $"^{Name}_p[0-9]{{8}}$";

    /// <summary>The day in a partition's name, or null when the name is not one this code makes.</summary>
    public DateOnly? DayOf(string partitionName)
    {
        var prefix = Name + "_p";
        if (!partitionName.StartsWith(prefix, StringComparison.Ordinal) || partitionName.Length != prefix.Length + 8)
        {
            return null;
        }

        if (!DateOnly.TryParseExact(
                partitionName[prefix.Length..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        {
            return null;
        }

        return WebhookDeliveryPartitioning.WindowName(Name, day) == partitionName ? day : null;
    }

    private static string Quote(string schema, string name)
    {
        WebhookDeliveryPartitioning.RequireName(schema);
        WebhookDeliveryPartitioning.RequireName(name);
        return $"\"{schema}\".\"{name}\"";
    }
}
