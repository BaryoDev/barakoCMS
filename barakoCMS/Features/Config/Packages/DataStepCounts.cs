using System.Diagnostics;
using barakoCMS.Core;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;

namespace barakoCMS.Features.Config.Packages;

/// <summary>
/// How many of the caller's tenant's entries each listed data step would change, counted through the
/// request's session and so in that tenant. Nothing is written.
/// </summary>
/// <remarks>
/// <para>
/// Names reach SQL only as <c>?</c> parameters, in the pattern of <c>ChangeFieldValues</c>, never in the
/// text of a query. A default's value is not read here at all. A field is matched ignoring case, as an
/// entry's keys are, and a null counts as no value. The text of a summary names the type and the fields,
/// and never a value.
/// </para>
/// </remarks>
internal static partial class DataStepCounts
{
    private const string HoldsValueSql =
        "exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb)";

    private const string LacksValueSql =
        "not exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb)";

    private const string HoldsBothSql =
        "exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb) "
        + "and exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb)";

    private const string HoldsTextSql =
        "exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and jsonb_typeof(e.value) = 'string' and e.value <> '\"\"'::jsonb)";

    private const string HoldsEitherSql =
        "(exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb) "
        + "or exists (select 1 from jsonb_each(d.data -> 'Data') e where lower(e.key) = ? and e.value <> 'null'::jsonb))";

    /// <summary>
    /// Counts the entries each step would change. A rename, a default and a split are counted in SQL. A convert and a step of
    /// a module's kind are counted by running what the step does over the entries it could change, which is bounded: the
    /// steps of one upgrade read at most 5000 entries between them and 30 seconds, and a step past either is counted by the
    /// entries it would have to read and carries the reason an install of it is refused.
    /// </summary>
    /// <remarks>
    /// <paramref name="definitions"/> are the types as the tenant will hold them, by normalized name, for the steps that read
    /// values by the field's type. A type left out is read from the session.
    /// </remarks>
    public static async Task<List<UpgradeDataStep>> CountAsync(
        IDocumentSession session, IEnumerable<DataStep> steps, CancellationToken ct,
        ModuleDataStepKinds? kinds = null, IReadOnlyDictionary<string, ContentTypeDefinition>? definitions = null,
        Microsoft.Extensions.Logging.ILogger? logger = null, Stopwatch? clock = null, TimeSpan? budget = null)
    {
        var counted = new List<UpgradeDataStep>();
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var scan = new Scan(kinds, definitions, logger, clock, budget);
        foreach (var step in steps)
        {
            var type = ContentTypeName.Normalize(step.Type);
            if (!totals.TryGetValue(type, out var total))
            {
                total = totals[type] = await session.Query<barakoCMS.Models.Content>()
                    .Where(c => c.ContentType.ToLower() == type).CountAsync(ct);
            }

            counted.Add(step.Kind switch
            {
                DataStepKinds.RenameField => await RenameAsync(session, step, type, total, ct),
                DataStepKinds.SetDefault => await DefaultAsync(session, step, type, total, ct),
                DataStepKinds.SplitField => await SplitAsync(session, step, type, total, ct),
                _ => await ScanAsync(session, step, type, total, scan, ct),
            });
        }

        return counted;
    }

    /// <summary>
    /// The entries of a type a step would change: a rename's hold a value under the old name, a default's hold
    /// none under the field. The counts and the run read the same query, so a run changes what the plan counted.
    /// </summary>
    public static IQueryable<barakoCMS.Models.Content> Matching(IQuerySession session, DataStep step, string type)
    {
        var inType = session.Query<barakoCMS.Models.Content>().Where(c => c.ContentType.ToLower() == type);
        if (step.Kind is not (DataStepKinds.RenameField or DataStepKinds.SetDefault or DataStepKinds.SplitField or DataStepKinds.Convert))
        {
            return inType;
        }

        var lowered = (step.Kind == DataStepKinds.RenameField ? step.From : step.Field)!.ToLowerInvariant();
        return step.Kind switch
        {
            DataStepKinds.SetDefault => inType.Where(c => c.MatchesSql(LacksValueSql, lowered)),
            DataStepKinds.SplitField => inType.Where(c => c.MatchesSql(HoldsTextSql, lowered)),
            _ => inType.Where(c => c.MatchesSql(HoldsValueSql, lowered)),
        };
    }

    private static async Task<UpgradeDataStep> RenameAsync(IDocumentSession session, DataStep step, string type, int total, CancellationToken ct)
    {
        var fromName = step.From!.ToLowerInvariant();
        var toName = step.To!.ToLowerInvariant();
        var entries = total == 0 ? 0 : await Matching(session, step, type).CountAsync(ct);
        var skipped = entries == 0 ? 0 : await session.Query<barakoCMS.Models.Content>()
            .Where(c => c.ContentType.ToLower() == type && c.MatchesSql(HoldsBothSql, fromName, toName)).CountAsync(ct);

        var summary = total == 0
            ? $"'{step.Type}' has no entries, so renaming '{step.From}' to '{step.To}' changes none."
            : entries == 0
                ? $"No entry of '{step.Type}' holds a value in '{step.From}', so the rename changes none of its {total} entries."
                : $"Moves the value of '{step.From}' to '{step.To}' in {entries} of {total} entries of '{step.Type}'."
                  + (skipped > 0 ? $" {skipped} already hold a value in '{step.To}' and keep it, and their old value is dropped." : string.Empty);

        return Of(step, entries, skipped, total, summary);
    }

    private static async Task<UpgradeDataStep> DefaultAsync(IDocumentSession session, DataStep step, string type, int total, CancellationToken ct)
    {
        var entries = total == 0 ? 0 : await Matching(session, step, type).CountAsync(ct);

        var summary = total == 0
            ? $"'{step.Type}' has no entries, so setting a default for '{step.Field}' changes none."
            : entries == 0
                ? $"Every entry of '{step.Type}' already holds a value in '{step.Field}', so the default is set on none of its {total} entries."
                : $"Sets the default of '{step.Field}' on {entries} of {total} entries of '{step.Type}' that hold no value there.";

        return Of(step, entries, 0, total, summary);
    }

    private static UpgradeDataStep Of(DataStep step, int entries, int skipped, int total, string summary, string? refusal = null) => new()
    {
        Id = step.Id,
        Kind = step.Kind,
        Type = step.Type,
        From = step.From,
        To = step.To,
        Field = step.Field,
        Fields = step.Fields is null ? null : [.. step.Fields],
        Refusal = refusal,
        Entries = entries,
        Skipped = skipped,
        Total = total,
        Summary = summary,
    };
}
