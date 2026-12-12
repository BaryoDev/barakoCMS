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
/// realtime, webhooks and rollup drains react as they do for a rename.
/// </summary>
/// <remarks>
/// <para>
/// It counts again first, in the transaction and under the type locks the configuration apply took, and
/// refuses when a count is not the one the plan and its token carried. A step reads only the entries that
/// still need it, so running one again over what it wrote finds nothing. A step the writer refuses, the
/// cap on entries or the time budget end the run with errors, and the engine rolls the whole upgrade back.
/// </para>
/// <para>
/// A field change running on a step's type is refused before this runs: every step type is in the file's
/// <c>contentTypes</c> section, so the apply took its exclusive lock and the config provider refuses the
/// whole apply while a change runs on it. A recompute the same apply started is its own, and is written
/// after the commit, so the writer here does not wait for it.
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
        IReadOnlySet<string> locked, Guid by, TimeSpan budget, CancellationToken ct)
    {
        if (steps.Count == 0)
        {
            return new DataStepOutcome(0, 0, []);
        }

        // Not taken on the word of the listing: a type the apply did not lock could take writes while its entries are rewritten.
        if (steps.FirstOrDefault(s => !locked.Contains(ContentTypeName.Normalize(s.Type))) is { } unlocked)
        {
            return DataStepOutcome.Refused($"Data step '{unlocked.Id}': '{unlocked.Type}' is not a content type this upgrade locked, so its entries are not rewritten. Nothing was applied.");
        }

        var counted = await DataStepCounts.CountAsync(session, steps, ct);
        if (Moved(planned, counted) is { Count: > 0 } moved)
        {
            return new DataStepOutcome(0, 0, moved);
        }

        if (OverCap(counted) is { } over)
        {
            return DataStepOutcome.Refused($"{over} Nothing was applied.");
        }

        var writer = new ContentWriter(session, new ContentSourcingPolicyService(session), scope.GetRequiredService<IConfiguration>())
        {
            WritesForFieldChange = true,
        };
        var clock = Stopwatch.StartNew();
        var changed = 0;
        foreach (var (step, expected) in steps.Zip(counted))
        {
            var (entries, error) = await RunStepAsync(session, writer, step, by, clock, budget, ct);
            if (error is not null)
            {
                return DataStepOutcome.Refused(error);
            }

            changed += entries;
            if (entries != expected.Entries)
            {
                return DataStepOutcome.Refused($"Data step '{step.Id}': it rewrote {entries} entries of '{step.Type}' and the count said {expected.Entries}. Nothing was applied. Plan again.");
            }
        }

        return new DataStepOutcome(steps.Count, changed, []);
    }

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

    private static async Task<(int Entries, string? Error)> RunStepAsync(
        IDocumentSession session, ContentWriter writer, DataStep step, Guid by, Stopwatch clock, TimeSpan budget, CancellationToken ct)
    {
        var definition = await session.Query<ContentTypeDefinition>().FirstNamedOrNullAsync(step.Type, ct);
        if (definition is null)
        {
            return (0, $"Data step '{step.Id}': the content type '{step.Type}' is not there to write entries of. Nothing was applied.");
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
                return (written, $"Data step '{step.Id}': the steps ran past {DataStep.MaxRunSeconds} seconds, after {written} entries of '{step.Type}'. Nothing was applied.");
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
                if (Rewrite(step, definition, content, by) is not { } @event)
                {
                    continue;
                }

                try
                {
                    await writer.AppendAsync(content, @event, ct);
                }
                catch (Exception e) when (e is ContentUniquenessException or ContentTypeBusyException)
                {
                    return (written, $"Data step '{step.Id}': an entry of '{step.Type}' cannot be written ({Reason(e)}). Nothing was applied.");
                }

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

    /// <summary>The event that rewrites one entry for a step, or null when the entry needs nothing.</summary>
    private static ContentFieldChanged? Rewrite(DataStep step, ContentTypeDefinition definition, barakoCMS.Models.Content content, Guid by)
    {
        var data = step.Kind == DataStepKinds.RenameField
            ? DataStepRewrite.Rename(content.Data, step.From!, step.To!)
            : DataStepRewrite.SetDefault(content.Data, step.Field!, DataStepRewrite.ValueOf(step.Value));
        return data is null
            ? null
            : new ContentFieldChanged(content.Id, step.From ?? step.Field!, data, FieldChanges.SearchText(content, definition, data), by, DateTime.UtcNow);
    }

    /// <summary>Why a write was refused, in words that hold nothing of the entry.</summary>
    private static string Reason(Exception e) => e is ContentUniquenessException
        ? "a uniqueness rule of the type refuses it"
        : "a change to the type is running";
}
