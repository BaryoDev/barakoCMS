using System.Diagnostics;
using barakoCMS.Core;
using barakoCMS.Core.Interfaces;
using barakoCMS.Events;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Config.Packages;

/// <summary>What the data steps of an upgrade did, or why they could not: steps run, entries rewritten, and errors that name a step and never a value.</summary>
internal sealed record DataStepOutcome(int Steps, int Entries, List<string> Errors)
{
    public static DataStepOutcome Refused(params string[] errors) => new(0, 0, [.. errors]);
}

/// <summary>
/// Runs the data steps an upgrade lists, inside the upgrade's own transaction, after the configuration
/// is staged. The entries are rewritten with <see cref="ContentFieldChanged"/> events through the content
/// writer, the event a field change job writes, so the projections, workflows that wait on a field,
/// realtime and rollup drains react as they do for a rename. The reactions run after the upgrade commits.
/// </summary>
/// <remarks>
/// <para>
/// It counts again first, in the transaction and under the type locks the configuration apply took, and
/// refuses when a count is not the one the plan and its token carried. A step reads only the entries that
/// still need it, so running one again over what it wrote finds nothing. The
/// cap on entries, the time budget or a step that no longer fits the type end the run with errors, and the engine rolls the whole upgrade back.
/// </para>
/// <para>
/// The apply takes the exclusive type lock of every type a step names, whether or not the file changes
/// the type (<see cref="ConfigEngine"/>, <c>rewrittenTypes</c>), in the order of the configuration locks.
/// A type the file's <c>contentTypes</c> section names was checked for a field change running by the
/// config provider. Any other is checked here. A recompute the same apply started is on a type of the
/// section, is written after the commit, and the writer here does not wait for it.
/// </para>
/// </remarks>
internal static class DataStepRun
{
    private const int BatchSize = 200;

    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(DataStep.MaxRunSeconds);

    /// <summary>
    /// Runs before each step reads its entries. A test uses it to change the tenant between two steps, since
    /// no stored value makes the writer refuse an entry of a step that passed its checks.
    /// </summary>
    internal static Func<DataStep, CancellationToken, Task>? BeforeStepForTests { get; set; }

    /// <summary>Runs before each entry a step writes. A test uses it to pass the time budget in the middle of a batch.</summary>
    internal static Func<DataStep, CancellationToken, Task>? BeforeEntryForTests { get; set; }

    /// <summary>Why a plan that rewrites this many entries cannot be installed, or null when it fits.</summary>
    public static string? OverCap(IEnumerable<UpgradeDataStep> counted)
    {
        var entries = counted.Sum(s => s.Entries);
        return entries > DataStep.MaxEntriesPerUpgrade
            ? $"This upgrade's data steps would rewrite {entries} entries, and one upgrade rewrites at most {DataStep.MaxEntriesPerUpgrade}."
            : null;
    }

    public static async Task<DataStepOutcome> RunAsync(
        IServiceProvider scope, IDocumentSession session, IReadOnlyList<DataStep> steps, IReadOnlyList<UpgradeDataStep> planned,
        IReadOnlySet<string> applied, Guid by, TimeSpan budget, CancellationToken ct)
    {
        if (steps.Count == 0)
        {
            return new DataStepOutcome(0, 0, []);
        }

        if (await RefusedTypeAsync(session, steps, applied, ct) is { } refusal)
        {
            return DataStepOutcome.Refused(refusal);
        }

        // The plan checked the steps against the files. The entries are written under the type as the tenant holds it
        // now, which is not the file's for a type the apply left as it is, so the checks are made again on that.
        var live = await session.Query<ContentTypeDefinition>().ToListAsync(ct);
        if (DataStepRules.CheckLive(steps, live) is { Count: > 0 } stale)
        {
            return new DataStepOutcome(0, 0, [.. stale.Select(e => $"{e} Nothing was applied.")]);
        }

        // One clock for the count and the run: both are inside the transaction that holds the types' locks.
        var clock = Stopwatch.StartNew();
        var kinds = scope.GetService<ModuleDataStepKinds>();
        var logger = scope.GetService<ILoggerFactory>()?.CreateLogger("barakoCMS.Features.Config.Packages.DataStepRun");
        var counted = await DataStepCounts.CountAsync(session, steps, ct, kinds, live.GroupBy(t => ContentTypeName.Normalize(t.Name)).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal), logger, clock, budget);
        if (Moved(planned, counted) is { Count: > 0 } moved)
        {
            return new DataStepOutcome(0, 0, moved);
        }

        if (Refusals(counted) is { Count: > 0 } refused)
        {
            return new DataStepOutcome(0, 0, [.. refused.Select(r => $"{r} Nothing was applied.")]);
        }

        if (OverCap(counted) is { } over)
        {
            return DataStepOutcome.Refused($"{over} Nothing was applied.");
        }

        var writer = new ContentWriter(session, new ContentSourcingPolicyService(session), scope.GetRequiredService<IConfiguration>())
        {
            WritesForFieldChange = true,
        };
        var changed = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var (entries, error) = await RunStepAsync(session, writer, step, kinds, logger, by, clock, budget, ct);
            if (error is not null)
            {
                return DataStepOutcome.Refused(error);
            }

            changed += entries;

            // A step that names a field an earlier step of the same type wrote is counted by the plan before that
            // step ran, so it can rewrite fewer entries than counted, and never more.
            var dependent = DependsOnEarlier(steps, i);
            if (dependent ? entries > counted[i].Entries : entries != counted[i].Entries)
            {
                return DataStepOutcome.Refused($"Data step '{step.Id}': it rewrote {entries} entries of '{step.Type}' and the count said {counted[i].Entries}. Nothing was applied. Plan again.");
            }
        }

        return new DataStepOutcome(steps.Count, changed, []);
    }

    /// <summary>The normalized names of the types the steps rewrite, lowest first. The apply takes their exclusive type lock.</summary>
    public static List<string> TypesOf(IEnumerable<DataStep> steps) =>
        [.. steps.Select(s => ContentTypeName.Normalize(s.Type)).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>
    /// Why the steps cannot run on the types they name, or null. The apply took the exclusive lock of each type
    /// the steps name, whether or not the file's section changes it (<see cref="ConfigEngine"/>). A type the file's
    /// own <c>contentTypes</c> section names (<paramref name="applied"/>) was checked for a field change running by
    /// the config provider. Any other is checked here, since the provider never looked at it. A recompute the
    /// apply itself started is on a type of that section, so it is not read as another change.
    /// </summary>
    private static async Task<string?> RefusedTypeAsync(
        IDocumentSession session, IReadOnlyList<DataStep> steps, IReadOnlySet<string> applied, CancellationToken ct)
    {
        foreach (var step in steps)
        {
            if (!applied.Contains(ContentTypeName.Normalize(step.Type))
                && await FieldChanges.RunningAsync(session, step.Type, ct) is { } running)
            {
                return $"Data step '{step.Id}': {FieldChanges.Busy(running)} Nothing was applied.";
            }
        }

        return null;
    }

    /// <summary>Whether a step before this one, on the same type, names a field this step names, so what this one finds depends on what that one wrote.</summary>
    internal static bool DependsOnEarlier(IReadOnlyList<DataStep> steps, int index)
    {
        var step = steps[index];
        var mine = FieldsOf(step);
        return steps.Take(index).Any(earlier =>
            string.Equals(ContentTypeName.Normalize(earlier.Type), ContentTypeName.Normalize(step.Type), StringComparison.Ordinal)
            && FieldsOf(earlier).Any(f => mine.Contains(f)));
    }

    internal static HashSet<string> FieldsOf(DataStep step) =>
        new(new[] { step.From, step.To, step.Field }.OfType<string>().Concat(step.Fields ?? []), StringComparer.OrdinalIgnoreCase);

    /// <summary>What a step could not count or would not do, one line per step, for a plan that must not be installed. Names a step and numbers, never a value.</summary>
    public static List<string> Refusals(IEnumerable<UpgradeDataStep> counted) =>
        [.. counted.Where(s => s.Refusal is not null).Select(s => s.Refusal!)];

    /// <summary>The counts the plan carried that the tenant no longer has, one line per step. Names a step and numbers, never a value.</summary>
    private static List<string> Moved(IReadOnlyList<UpgradeDataStep> planned, List<UpgradeDataStep> counted)
    {
        var moved = new List<string>();
        for (var i = 0; i < counted.Count; i++)
        {
            var was = i < planned.Count ? planned[i] : null;
            if (was is null || was.Id != counted[i].Id
                || (was.Entries, was.Skipped, was.Total) != (counted[i].Entries, counted[i].Skipped, counted[i].Total))
            {
                moved.Add($"Data step '{counted[i].Id}': the entries of '{counted[i].Type}' changed since the plan, so the plan's counts are not the tenant's now. "
                    + "Nothing was applied. Plan again.");
            }
        }

        return moved;
    }

    /// <summary>The type's definition, or why the step cannot write: the type is not there, or does not declare a field the step writes.</summary>
    private static async Task<(ContentTypeDefinition Definition, string? Refusal)> DefinitionAsync(
        IDocumentSession session, DataStep step, CancellationToken ct)
    {
        var definition = await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(step.Type, ct);
        if (definition is null)
        {
            return (null!, $"Data step '{step.Id}': the content type '{step.Type}' is not there to write entries of. Nothing was applied.");
        }

        return DataStepRewriter.Written(step).FirstOrDefault(n => DataStepRewriter.Declared(definition, n) is null) is { } missing
            ? (definition, $"Data step '{step.Id}': '{missing}' is not a field of '{step.Type}' as this tenant holds it now. Nothing was applied.")
            : (definition, null);
    }

    private static async Task<(int Entries, string? Error)> RunStepAsync(
        IDocumentSession session, ContentWriter writer, DataStep step, ModuleDataStepKinds? kinds, ILogger? logger, Guid by, Stopwatch clock, TimeSpan budget, CancellationToken ct)
    {
        var (definition, refusal) = await DefinitionAsync(session, step, ct);
        if (refusal is not null)
        {
            return (0, refusal);
        }

        if (BeforeStepForTests is { } hook)
        {
            await hook(step, ct);
        }

        var type = ContentTypeName.Normalize(step.Type);
        var written = 0;
        Guid? cursor = null;
        while (true)
        {
            if (clock.Elapsed > budget)
            {
                return (written, OutOfTime(step, written));
            }

            var matching = DataStepCounts.Matching(session, step, type);
            var batch = await (cursor is { } at ? matching.Where(c => c.Id > at) : matching).OrderBy(c => c.Id).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                RecordRename(session, step, definition.Name, written, by);
                return (written, null);
            }

            foreach (var content in batch)
            {
                var (@event, failure) = Rewrite(step, definition, kinds, logger, content, by);
                if (failure is not null)
                {
                    return (written, failure);
                }

                if (@event is null)
                {
                    continue;
                }

                if (BeforeEntryForTests is { } beforeEntry)
                {
                    await beforeEntry(step, ct);
                }

                if (clock.Elapsed > budget)
                {
                    return (written, OutOfTime(step, written));
                }

                // No refusal to catch: the writer's uniqueness check exempts an entry that held its values before, a
                // step never changes a field a rule names, and writers of the type wait on its lock.
                await writer.AppendAsync(content, @event, ct);
                written++;
            }

            cursor = batch[^1].Id;
            await session.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// A rename leaves the old name in every older version of every entry, so the type's lineage has to know it: the
    /// history of a field masks the names it had before, and reads them from the type's completed renames. It is stored
    /// whether or not an entry held a value, since a version written long ago may still hold the old name.
    /// </summary>
    private static void RecordRename(IDocumentSession session, DataStep step, string type, int rewritten, Guid by)
    {
        if (step.Kind != DataStepKinds.RenameField)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        session.Store(new FieldChange
        {
            Id = Guid.NewGuid(),
            ContentType = type,
            Field = step.From!,
            Kind = FieldChangeKind.Rename,
            NewName = step.To,
            State = FieldChangeState.Completed,
            Processed = rewritten,
            Total = rewritten,
            RequestedBy = by,
            StartedAt = now,
            UpdatedAt = now,
            CompletedAt = now,
        });
    }

    /// <summary>The event that rewrites one entry for a step, null when the entry needs nothing, or why the step cannot go on.</summary>
    private static (ContentFieldChanged? Event, string? Failure) Rewrite(
        DataStep step, ContentTypeDefinition definition, ModuleDataStepKinds? kinds, ILogger? logger, barakoCMS.Models.Content content, Guid by)
    {
        var result = DataStepRewriter.Apply(step, definition, content.Data, kinds, logger);
        if (result.Error is not null)
        {
            return (null, result.Error);
        }

        if (result.Lost)
        {
            return (null, $"Data step '{step.Id}': an entry of '{step.Type}' holds a value of '{step.Field}' that does not become a value of the new type. Nothing was applied.");
        }

        return (result.Data is null
            ? null
            : new ContentFieldChanged(content.Id, step.From ?? step.Field ?? step.Fields![0], result.Data, FieldChanges.SearchText(content, definition, result.Data), by, DateTime.UtcNow), null);
    }

    private static string OutOfTime(DataStep step, int written) =>
        $"Data step '{step.Id}': the steps ran past {DataStep.MaxRunSeconds} seconds, after {written} entries of '{step.Type}'. Nothing was applied.";
}
