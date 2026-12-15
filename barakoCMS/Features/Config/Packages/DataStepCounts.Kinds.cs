using System.Diagnostics;
using barakoCMS.Core;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;

namespace barakoCMS.Features.Config.Packages;

/// <summary>The counts of the kinds beyond a rename and a default: a split in SQL, and a convert and a module's kind by a read.</summary>
internal static partial class DataStepCounts
{
    private const int BatchSize = 200;

    /// <summary>What the steps of one count read so far, against what they may read between them.</summary>
    private sealed class Scan(
        ModuleDataStepKinds? kinds, IReadOnlyDictionary<string, ContentTypeDefinition>? definitions, Microsoft.Extensions.Logging.ILogger? logger, Stopwatch? clock, TimeSpan? budget)
    {
        public Microsoft.Extensions.Logging.ILogger? Logger { get; } = logger;

        public ModuleDataStepKinds? Kinds { get; } = kinds;

        public IReadOnlyDictionary<string, ContentTypeDefinition>? Definitions { get; } = definitions;

        public int Read { get; set; }

        public Stopwatch Clock { get; } = clock ?? Stopwatch.StartNew();

        public TimeSpan Budget { get; } = budget ?? DataStepRun.Budget;
    }

    private static async Task<UpgradeDataStep> SplitAsync(IDocumentSession session, DataStep step, string type, int total, CancellationToken ct)
    {
        // Before any entry is counted: the plan runs before the apply, so the tenant's type still holds the source, and a source that is not Public there is
        // one whose values reads mask, which a count of the entries that hold one would show. At the install the apply has taken the source out, and nothing is left to read.
        var live = await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(step.Type, ct);
        if (live?.Fields.FieldNamed(step.Field) is { } held
            && DataStepRules.SplitPublicErrors(step, held, "in the type as this tenant holds it now", source: true) is [var hidden, ..])
        {
            return Of(step, 0, 0, total, $"An install of this step is refused: {Reason(hidden)}", hidden);
        }

        var source = step.Field!.ToLowerInvariant();
        var entries = total == 0 ? 0 : await Matching(session, step, type).CountAsync(ct);
        var skipped = entries == 0 ? 0 : await session.Query<barakoCMS.Models.Content>()
            .Where(c => c.ContentType.ToLower() == type
                && c.MatchesSql(HoldsTextSql + " and " + HoldsEitherSql, source, step.Fields![0].ToLowerInvariant(), step.Fields[1].ToLowerInvariant()))
            .CountAsync(ct);

        var summary = total == 0
            ? $"'{step.Type}' has no entries, so splitting '{step.Field}' changes none."
            : entries == 0
                ? $"No entry of '{step.Type}' holds text in '{step.Field}', so the split changes none of its {total} entries."
                : $"Splits the text of '{step.Field}' into '{step.Fields![0]}' and '{step.Fields[1]}' in {entries} of {total} entries of '{step.Type}'."
                  + (skipped > 0 ? $" {skipped} already hold a value in one of the two and keep it, and the old text is dropped." : string.Empty);

        return Of(step, entries, skipped, total, summary);
    }

    /// <summary>
    /// A convert or a step of a module's kind: the entries the step could change are read in batches and what the step does
    /// is run over each, so the count is the one the install makes. Nothing is written.
    /// </summary>
    private static async Task<UpgradeDataStep> ScanAsync(IDocumentSession session, DataStep step, string type, int total, Scan scan, CancellationToken ct)
    {
        var definition = scan.Definitions?.GetValueOrDefault(type)
            ?? await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(step.Type, ct);
        var live = await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(step.Type, ct);
        if (definition is null)
        {
            return Of(step, 0, 0, total, $"'{step.Type}' is not a content type this tenant holds.", $"Data step '{step.Id}': '{step.Type}' is not a content type this tenant holds.");
        }

        // Before any entry is read or counted: what the step would report is a count of values the caller may not read.
        if (NotPublic(step, definition, live) is { } hidden)
        {
            return Of(step, 0, 0, total, $"An install of this step is refused: {Reason(hidden)}", hidden);
        }

        var readable = total == 0 ? 0 : await Matching(session, step, type).CountAsync(ct);
        if (readable == 0)
        {
            return Of(step, 0, 0, total, total == 0
                ? $"'{step.Type}' has no entries, so this step changes none."
                : $"No entry of '{step.Type}' holds a value this step could change, so it changes none of its {total} entries.");
        }

        if (readable > DataStep.MaxEntriesPerUpgrade - scan.Read)
        {
            return Of(step, readable, 0, total,
                $"This step would read {readable} entries of '{step.Type}', and the steps of one upgrade read at most {DataStep.MaxEntriesPerUpgrade} between them.",
                $"Data step '{step.Id}': it would read {readable} entries of '{step.Type}', and the steps of one upgrade read at most {DataStep.MaxEntriesPerUpgrade} between them.");
        }

        scan.Read += readable;
        var (changed, lost, failure) = await ReadAsync(session, step, type, definition, scan, ct);
        var refusal = failure ?? (lost > 0
            ? $"Data step '{step.Id}': {lost} entries of '{step.Type}' hold a value of '{step.Field}' that does not become a value of the new type with this map. A convert never drops a value, so an install is refused. Add the value to the map, or correct the entries."
            : null);
        var summary = refusal is not null
            ? $"An install of this step is refused: {Reason(refusal)}"
            : changed == 0
                ? $"No entry of '{step.Type}' holds a value this step would change, of its {total} entries."
                : step.Kind == DataStepKinds.Convert
                    ? $"Converts the value of '{step.Field}' in {changed} of {total} entries of '{step.Type}'."
                    : $"Runs the step of the module on {changed} of {total} entries of '{step.Type}'.";

        return Of(step, changed, lost, total, summary, refusal);
    }

    /// <summary>
    /// The refusal for a field the step names that is not Public in the file's type or in the type as the tenant holds it
    /// now, or null. The live type is the one the caller's reads are masked by, so it decides as much as the file does. The
    /// sentence names the field and holds no value.
    /// </summary>
    private static string? NotPublic(DataStep step, ContentTypeDefinition file, ContentTypeDefinition? live)
    {
        IEnumerable<string> names = step.Kind == DataStepKinds.Convert ? [step.Field!] : step.Fields ?? [];
        foreach (var name in names)
        {
            foreach (var (definition, where) in new[] { (file, "in this file"), (live, "in the type as this tenant holds it now") })
            {
                if (definition?.Fields.FieldNamed(name) is { } field && DataStepRules.NotReadErrors(step, field, where) is { Count: > 0 } errors)
                {
                    return errors[0];
                }
            }
        }

        return null;
    }

    private static string Reason(string refusal) => refusal[(refusal.IndexOf("': ", StringComparison.Ordinal) + 3)..];

    private static async Task<(int Changed, int Lost, string? Failure)> ReadAsync(
        IDocumentSession session, DataStep step, string type, ContentTypeDefinition definition, Scan scan, CancellationToken ct)
    {
        int changed = 0, lost = 0;
        Guid? cursor = null;
        while (true)
        {
            var matching = Matching(session, step, type);
            var batch = await (cursor is { } at ? matching.Where(c => c.Id > at) : matching).OrderBy(c => c.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                return (changed, lost, null);
            }

            foreach (var content in batch)
            {
                if (scan.Clock.Elapsed > scan.Budget)
                {
                    return (changed, lost, $"Data step '{step.Id}': the steps ran past {DataStep.MaxRunSeconds} seconds while they were counted.");
                }

                var result = DataStepRewriter.Apply(step, definition, content.Data, scan.Kinds, scan.Logger);
                if (result.Error is not null)
                {
                    return (changed, lost, result.Error.Replace(" Nothing was applied.", string.Empty, StringComparison.Ordinal));
                }

                changed += result.Data is null ? 0 : 1;
                lost += result.Lost ? 1 : 0;
            }

            cursor = batch[^1].Id;
        }
    }
}
