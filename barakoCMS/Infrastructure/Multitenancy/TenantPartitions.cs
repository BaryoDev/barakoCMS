using JasperFx;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Infrastructure.Multitenancy;

/// <summary>
/// The tenant partitions a background pass visits.
/// </summary>
/// <remarks>
/// Two sources, chosen by whether Postgres enforces the tenant filter (#877).
///
/// With enforcement off, the rows themselves, through the <c>select distinct tenant_id</c> the
/// caller names. That cannot miss a partition, including one written under an <c>X-Tenant</c>
/// header naming a slug that has no <see cref="Tenant"/> document, which nothing refuses.
///
/// With enforcement on, that query cannot work. The policy compares <c>tenant_id</c> with
/// <c>app.tenant_id</c>, a bare connection never sets it, and <c>FORCE</c> binds the owner too, so
/// it errors on a fresh connection and sees a single tenant on a reused one. The registry is read
/// instead: every tenant, active or not, because a run queued before a tenant was deactivated still
/// has to execute, plus the default partition. <see cref="Tenant"/> is single tenanted, so reading
/// it needs no tenant. It is read on every call, so a tenant created after startup is visited on the
/// next pass. The caller runs its own filter inside a session opened for each partition, which does
/// set <c>app.tenant_id</c>.
///
/// What enforcement costs here: one query per registered tenant per pass rather than one query in
/// total, paid again on every pass, so a runner draining a backlog pays it per attempt it claims.
/// A partition holding rows with no registry entry is not reached.
///
/// With enforcement off, a job that can say in one query which tenants have work due narrows the list
/// with <see cref="ListDueAsync"/> or <see cref="NarrowToDueAsync"/>, so a pass over idle tenants costs
/// the same at any number of them.
///
/// A tenant that is being erased, or was, is left out of every list (<see cref="IsLeftAlone"/>): a pass
/// that visited it would claim work in it, or write into the partition after the erase removed what was there.
///
/// A scratch tenant (<see cref="ScratchTenants"/>) is left out of every list too, whichever way the list is
/// read. With no <see cref="Tenant"/> row it is never in the registry, but the rows read in Single mode
/// without enforcement name every partition that holds one, and a pass that visited a scratch partition
/// would send what a run only meant to test.
/// </remarks>
internal static class TenantPartitions
{
    /// <summary>Whether Postgres enforces the tenant filter, read from the key the store was built with.</summary>
    public static bool Enforced(IConfiguration configuration) =>
        configuration.GetValue(DatabaseTenancy.EnabledKey, false);

    /// <summary>Whether a background pass leaves the tenant alone: an erase has started on it, or finished.</summary>
    public static bool IsLeftAlone(Tenant tenant) => tenant.Erasure is not null || tenant.Status == TenantStatus.Erased;

    /// <summary>
    /// What <see cref="ListAsync"/> gives, less the tenants with nothing due. With enforcement off the
    /// due query goes first, so a pass with nothing due anywhere sends that one query and lists no tenant.
    /// </summary>
    /// <remarks>
    /// Where <see cref="ListAsync"/> would read the rows, the tenants with due rows are that list already
    /// narrowed, so the whole table is not read for it.
    /// </remarks>
    /// <param name="store">The store the jobs share.</param>
    /// <param name="configuration">Says whether the database enforces tenancy, and the tenancy mode.</param>
    /// <param name="distinctTenantIdsSql">The query for <see cref="ListAsync"/>.</param>
    /// <param name="dueTenantIdsSql">Selects the tenant ids with work due at <c>@now</c>. Too many is fine, too few is not.</param>
    /// <param name="now">The time the job tests due work against.</param>
    /// <param name="logger">Told when the due query fails, which lists every tenant.</param>
    /// <param name="ct">Ends the pass.</param>
    public static async Task<IReadOnlyList<string>> ListDueAsync(
        IDocumentStore store, IConfiguration configuration, string distinctTenantIdsSql,
        string dueTenantIdsSql, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        if (await DueAsync(store, configuration, dueTenantIdsSql, now, logger, ct) is not { } due)
        {
            return await ListAsync(store, configuration, distinctTenantIdsSql, ct);
        }

        if (due.Count == 0)
        {
            return [];
        }

        return ServesDefaultPartition(configuration)
            ? await WithoutLeftAloneAsync(store, [.. due], ct)
            : (await RegisteredInMultiAsync(store, ct)).Where(due.Contains).ToList();
    }

    /// <summary>
    /// The listed tenants that have work due, asked in one query. The answer only ever removes tenants
    /// from the list and keeps its order, so a tenant the list leaves out stays out.
    /// </summary>
    /// <remarks>
    /// The list comes back as it is under enforcement, where a query across tenants cannot be asked, and
    /// when the query failed, so one bad query cannot stop the job.
    /// </remarks>
    public static async Task<IReadOnlyList<string>> NarrowToDueAsync(
        IDocumentStore store, IConfiguration configuration, IReadOnlyList<string> listed,
        string dueTenantIdsSql, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        if (listed.Count == 0 || await DueAsync(store, configuration, dueTenantIdsSql, now, logger, ct) is not { } due)
        {
            return listed;
        }

        return listed.Where(due.Contains).ToList();
    }

    /// <summary>The tenants with work due, or null when enforcement is on or the query failed, which is logged.</summary>
    private static async Task<HashSet<string>?> DueAsync(
        IDocumentStore store, IConfiguration configuration, string dueTenantIdsSql, DateTimeOffset now, ILogger logger, CancellationToken ct)
    {
        if (Enforced(configuration))
        {
            return null;
        }

        try
        {
            return (await FromRowsAsync(store, dueTenantIdsSql, ct, now)).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Asking which tenants have work due failed; every listed tenant is visited this pass");
            return null;
        }
    }

    public static async Task<IReadOnlyList<string>> ListAsync(
        IDocumentStore store, IConfiguration configuration, string distinctTenantIdsSql, CancellationToken ct)
    {
        // In Multi, registered tenants and nothing else, whether or not Postgres enforces the
        // filter: rows in the default partition or under a slug nobody registered are left as they
        // are. Inactive tenants stay listed, for the reason given above.
        if (!ServesDefaultPartition(configuration))
        {
            return await RegisteredInMultiAsync(store, ct);
        }

        // The registry list always holds the default partition, so it too is checked against an erased default tenant.
        var partitions = Enforced(configuration)
            ? await FromRegistryAsync(store, ct)
            : await FromRowsAsync(store, distinctTenantIdsSql, ct);
        return await WithoutLeftAloneAsync(store, partitions, ct);
    }

    private static async Task<IReadOnlyList<string>> RegisteredInMultiAsync(IDocumentStore store, CancellationToken ct) =>
        (await FromRegistryAsync(store, ct))
            .Where(slug => slug != StorageConstants.DefaultTenantId && slug != Tenant.DefaultSlug)
            .ToList();

    private static async Task<IReadOnlyList<string>> WithoutLeftAloneAsync(
        IDocumentStore store, IReadOnlyList<string> partitions, CancellationToken ct)
    {
        var alone = (await TenantsAsync(store, ct)).Where(IsLeftAlone).Select(t => t.Slug).ToHashSet(StringComparer.Ordinal);
        return alone.Count == 0 ? partitions : partitions.Where(id => !alone.Contains(TenantScopes.SlugFor(id))).ToList();
    }

    /// <summary>Every tenant with only what a listing reads filled in. The rest of the document is not fetched.</summary>
    private static async Task<IReadOnlyList<Tenant>> TenantsAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await session.Query<Tenant>()
            .Select(t => new Tenant { Slug = t.Slug, Status = t.Status, Erasure = t.Erasure })
            .ToListAsync(ct);
    }

    /// <summary>Every registered tenant, active or not, and the default partition.</summary>
    public static async Task<IReadOnlyList<string>> FromRegistryAsync(IDocumentStore store, CancellationToken ct)
    {
        var slugs = (await TenantsAsync(store, ct)).Where(t => !IsLeftAlone(t)).Select(t => t.Slug);

        return slugs
            .Prepend(StorageConstants.DefaultTenantId)
            .Where(slug => !string.IsNullOrWhiteSpace(slug) && !ScratchTenants.IsScratch(slug))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static async Task<IReadOnlyList<string>> FromRowsAsync(
        IDocumentStore store, string distinctTenantIdsSql, CancellationToken ct, DateTimeOffset? now = null)
    {
        var partitions = new List<string>();

        await using var conn = store.Storage.Database.CreateConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = distinctTenantIdsSql;
        if (now is { } at)
        {
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter("now", at.ToUniversalTime()));
        }

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var partition = reader.GetString(0);
            if (!ScratchTenants.IsScratch(partition))
            {
                partitions.Add(partition);
            }
        }

        return partitions;
    }

    /// <summary>
    /// Whether background work visits the default partition: always, except in Multi, where it
    /// belongs to no tenant. Null is a caller built without configuration, which is Single.
    /// </summary>
    public static bool ServesDefaultPartition(IConfiguration? configuration) =>
        configuration is null || !TenancyOptions.FromConfiguration(configuration).IsMulti;

    /// <summary>
    /// Whether <see cref="ListAsync"/> answers from the registry, with enforcement on or in Multi,
    /// so a listed partition may hold nothing and is worth asking before a full pass over it.
    /// </summary>
    public static bool ListsFromRegistry(IConfiguration configuration) =>
        Enforced(configuration) || !ServesDefaultPartition(configuration);
}
