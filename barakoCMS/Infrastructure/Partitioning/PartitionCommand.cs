using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using JasperFx;
using Marten;

namespace barakoCMS.Infrastructure.Partitioning;

/// <summary>
/// <c>db-partition webhook-deliveries</c>: what the operator types to move an existing database to
/// the partitioned webhook delivery table, and the exit code a deploy reads.
/// </summary>
internal static class PartitionCommand
{
    public const string Name = "db-partition";
    public const string Target = "webhook-deliveries";

    private const string Usage =
        """
        db-partition webhook-deliveries              copy if needed, then swap to the partitioned table (stop the API first)
        db-partition webhook-deliveries --prepare    copy while the API serves, and stop before the swap
        db-partition webhook-deliveries --status     say where the move stands, change nothing
        db-partition webhook-deliveries --abort      remove a prepare that is not going to be swapped

        Run it with Webhooks__Partitioning__Enabled=true, the same setting the API will run with afterwards.
        Exit code 0 means the table is partitioned or the step finished. Anything else is 1.
        """;

    public static bool IsNamed(string[] args) => args.Length > 0 && args[0] == Name;

    /// <summary>Runs the command. <c>args</c> are the arguments after <c>db-partition</c>.</summary>
    public static async Task<int> RunAsync(
        IDocumentStore store, IConfiguration configuration, string[] args, TextWriter output, CancellationToken ct,
        MoveOptions? options = null)
    {
        var mode = args switch
        {
            [Target] => MoveMode.Move,
            [Target, "--prepare"] => MoveMode.Prepare,
            [Target, "--status"] => MoveMode.Status,
            [Target, "--abort"] => MoveMode.Abort,
            _ => (MoveMode?)null,
        };

        if (mode is null)
        {
            output.WriteLine(Usage);
            return 1;
        }

        // The partitioned declaration is what Marten writes the new table from. Without the setting the
        // build declares the old shape and the command would copy it onto itself.
        if (mode is MoveMode.Move or MoveMode.Prepare && !WebhookDeliveryPartitioning.IsEnabled(configuration))
        {
            output.WriteLine(
                $"refused    {WebhookDeliveryPartitioning.EnabledKey} is not on for this command. Turn it on here and for the API "
                + "that starts afterwards, so both declare the same table. Nothing was changed.");
            return 1;
        }

        var enforced = TenantPartitions.Enforced(configuration);
        var move = new WebhookDeliveryMove(
            store, tenantCt => TenantsAsync(store, enforced, tenantCt), enforced, output, options);
        return await move.RunAsync(mode.Value, ct);
    }

    /// <summary>
    /// Every tenant whose rows the copy has to reach. With the tenant filter enforced by the
    /// database that is the registry, erased tenants included, and the default tenant. Otherwise it
    /// is the tenants the rows themselves name, which cannot miss one.
    /// </summary>
    private static async Task<IReadOnlyList<string>> TenantsAsync(IDocumentStore store, bool enforced, CancellationToken ct)
    {
        if (!enforced)
        {
            return await TenantPartitions.FromRowsAsync(store, WebhookDeliveryMoveSql.DistinctTenants, ct);
        }

        await using var session = store.QuerySession();
        var registered = (await session.Query<Tenant>().ToListAsync(ct)).Select(t => t.Slug);
        return registered
            .Prepend(StorageConstants.DefaultTenantId)
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
