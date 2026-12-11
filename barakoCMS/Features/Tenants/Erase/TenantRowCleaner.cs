using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>What a run that removes a tenant's rows tells the drain loop, and hears back from it.</summary>
internal interface ITenantCleanRun
{
    /// <summary>Rows the run may still remove. At zero or below the drain stops with rows left.</summary>
    int Budget { get; set; }

    int BatchSize { get; }

    /// <summary>Things the run could not remove and will not try again in this call. A batch that removed nothing but moved this number is not the end.</summary>
    int Unresolved { get; }

    /// <summary>Runs before each batch. A throw stops the drain, for a run that has lost its lock.</summary>
    Task BeforeBatchAsync(CancellationToken ct);

    /// <summary>Runs after a batch that removed rows, with the step's name and the count.</summary>
    Task RemovedAsync(string name, int removed, CancellationToken ct);

    /// <summary>Runs after each batch that removed rows, once its count is recorded.</summary>
    Task AfterBatchAsync(CancellationToken ct);
}

/// <summary>
/// The steps that remove a tenant's rows and the loop that runs one, shared by the tenant erase and the
/// cleaning of a scratch tenant, so the two cannot drift on what a tenant's rows are.
/// </summary>
internal static class TenantRowCleaner
{
    internal const string EventStreamsName = "event streams";

    internal delegate Task<int> Batch(int size, CancellationToken ct);

    internal readonly record struct Step(string Name, Batch Run);

    /// <summary>
    /// The steps in the order they run: <paramref name="sources"/>, the event streams, the projection floors,
    /// <paramref name="late"/> sources, then what each <see cref="ITenantEraseCleanup"/> of the scope removes.
    /// </summary>
    public static List<Step> StepsFor(
        IDocumentStore store, string slug, IEnumerable<TenantRowSource> sources, IEnumerable<TenantRowSource> late, IServiceProvider scoped)
    {
        var steps = sources
            .Select(s => new Step(s.Name, (size, token) => s.EraseBatchAsync(store, slug, size, token)))
            .ToList();
        steps.Add(new(EventStreamsName, (size, token) => EventStreamsErase.BatchAsync(store, slug, size, token)));
        steps.Add(new(CoreTenantDocuments.ProjectionFloorsStore, (size, token) => ProjectionFloors.BatchAsync(store, slug, size, token)));
        steps.AddRange(late.Select(s => new Step(s.Name, (size, token) => s.EraseBatchAsync(store, slug, size, token))));

        foreach (var cleanup in scoped.GetServices<ITenantEraseCleanup>())
        {
            var each = cleanup;
            steps.Add(new(each.Name, (size, token) => each.CleanUpAsync(slug, size, token)));
        }

        return steps;
    }

    /// <summary>
    /// The places that can hold a tenant's rows and that no step here reaches, named: an undeclared document, a disabled
    /// module, a skipped library, a store the walker does not count. <paramref name="handled"/> names the uncounted
    /// stores the caller removes by other means. Empty means the steps cover every place the host knows of.
    /// </summary>
    public static List<string> UnknownPlaces(TenantDocumentInventory inventory, IReadOnlySet<string> handled)
    {
        var unknown = new List<string>();
        unknown.AddRange(inventory.Unregistered.Select(t => $"undeclared document {t.FullName}"));
        unknown.AddRange(inventory.DisabledModules.Select(m => $"disabled module {m}"));
        unknown.AddRange(inventory.SkippedLibraries.Select(l => $"skipped library {l}"));
        unknown.AddRange(inventory.NotCounted.Where(n => !handled.Contains(n.Name)).Select(n => $"uncounted store {n.Name}"));
        return unknown;
    }

    /// <summary>Removes batches until none is left or the run's budget is spent. False when it stopped with rows left.</summary>
    public static async Task<bool> DrainAsync(ITenantCleanRun run, Step step, CancellationToken ct)
    {
        while (true)
        {
            if (run.Budget <= 0)
            {
                return false;
            }

            await run.BeforeBatchAsync(ct);

            var unresolvedBefore = run.Unresolved;
            var removed = await step.Run(Math.Min(run.BatchSize, run.Budget), ct);
            if (removed == 0 && run.Unresolved == unresolvedBefore)
            {
                return true;
            }

            run.Budget -= removed;
            if (removed > 0)
            {
                await run.RemovedAsync(step.Name, removed, ct);
            }

            await run.AfterBatchAsync(ct);
        }
    }
}
