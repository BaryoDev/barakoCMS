using JasperFx;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Configuration;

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
/// with <see cref="NarrowToDueAsync"/>, so a pass over idle tenants sends the same number of queries at any
/// number of them. What those queries read still grows with the rows and the registry.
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

    // IsLeftAlone as SQL, so the database hands back slugs and no document. 3 is Erased, and a document
    // with no Status has not been erased: without the coalesce, negating this would drop it.
    private const string LeftAloneSql = "(d.data ->> 'Erasure' is not null or coalesce(d.data ->> 'Status', '0') = '3')";

    // The documents the model reads as Active: Status 0 or none, and no stored IsActive of false, which the
    // model takes as Suspended.
    private const string ActiveSql =
        "(coalesce(d.data ->> 'Status', '0') = '0' and (d.data -> 'IsActive') is distinct from 'false'::jsonb)";

    /// <summary>The slugs of the Active tenants, asked for without loading a tenant document.</summary>
    public static async Task<IReadOnlyList<string>> ActiveSlugsAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        return await session.Query<Tenant>().Where(t => t.MatchesSql(ActiveSql)).Select(t => t.Slug).ToListAsync(ct);
    }

    public static async Task<IReadOnlyList<string>> ListAsync(
        IDocumentStore store, IConfiguration configuration, string distinctTenantIdsSql, CancellationToken ct)
    {
        var listed = await ListAllAsync(store, configuration, distinctTenantIdsSql, ct);
        var alone = await LeftAloneAsync(store, ct);
        return alone.Count == 0 ? listed : listed.Where(id => !alone.Contains(TenantScopes.SlugFor(id))).ToList();
    }

    /// <summary>
    /// The listed tenants that have work due, asked in one query. The answer only ever removes tenants
    /// from <paramref name="listed"/> and keeps its order, so a tenant the list leaves out stays out.
    /// </summary>
    /// <remarks>
    /// Under enforcement a query across tenants cannot be asked, and the list comes back as it is. So does
    /// a list of one or none, where asking saves no visit worth having, and a list whose narrowing failed,
    /// which is logged, so one bad query cannot stop the job.
    ///
    /// <c>dueTenantIdsSql</c> selects the tenant ids with work due at <c>@now</c>. It may name too many
    /// tenants and never too few.
    /// </remarks>
    public static async Task<IReadOnlyList<string>> NarrowToDueAsync(
        IDocumentStore store, IConfiguration configuration, IReadOnlyList<string> listed,
        string dueTenantIdsSql, DateTimeOffset now, NarrowingFailures failures, CancellationToken ct)
    {
        if (listed.Count <= 1 || Enforced(configuration))
        {
            return listed;
        }

        try
        {
            var due = (await FromRowsAsync(store, dueTenantIdsSql, ct, now)).ToHashSet(StringComparer.Ordinal);
            failures.Succeeded();
            return listed.Where(due.Contains).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Note(ex);
            return listed;
        }
    }

    /// <summary>
    /// <see cref="NarrowToDueAsync"/> for a job that lists its partitions its own way.
    /// <paramref name="tenantId"/> is the tenant id the job's session for an entry reads.
    /// </summary>
    public static async Task<IReadOnlyList<T>> NarrowAsync<T>(
        IDocumentStore store, IConfiguration configuration, IReadOnlyList<T> partitions, Func<T, string> tenantId,
        string dueTenantIdsSql, NarrowingFailures failures, CancellationToken ct)
    {
        var listed = partitions.Select(tenantId).ToList();
        var due = (await NarrowToDueAsync(store, configuration, listed, dueTenantIdsSql, DateTimeOffset.UtcNow, failures, ct))
            .ToHashSet(StringComparer.Ordinal);
        return partitions.Where(p => due.Contains(tenantId(p))).ToList();
    }

    private static async Task<HashSet<string>> LeftAloneAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var slugs = await session.Query<Tenant>().Where(t => t.MatchesSql(LeftAloneSql)).Select(t => t.Slug).ToListAsync(ct);
        return slugs.ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<IReadOnlyList<string>> ListAllAsync(
        IDocumentStore store, IConfiguration configuration, string distinctTenantIdsSql, CancellationToken ct)
    {
        // In Multi, registered tenants and nothing else, whether or not Postgres enforces the
        // filter: rows in the default partition or under a slug nobody registered are left as they
        // are. Inactive tenants stay listed, for the reason given above.
        if (!ServesDefaultPartition(configuration))
        {
            return (await FromRegistryAsync(store, ct))
                .Where(slug => slug != StorageConstants.DefaultTenantId && slug != Tenant.DefaultSlug)
                .ToList();
        }

        return Enforced(configuration)
            ? await FromRegistryAsync(store, ct)
            : await FromRowsAsync(store, distinctTenantIdsSql, ct);
    }

    /// <summary>Every registered tenant, active or not, and the default partition.</summary>
    public static async Task<IReadOnlyList<string>> FromRegistryAsync(IDocumentStore store, CancellationToken ct)
    {
        await using var session = store.QuerySession();
        var slugs = await session.Query<Tenant>()
            .Where(t => t.MatchesSql("not " + LeftAloneSql))
            .Select(t => t.Slug)
            .ToListAsync(ct);

        return slugs
            .Prepend(StorageConstants.DefaultTenantId)
            .Where(slug => !string.IsNullOrWhiteSpace(slug) && !ScratchTenants.IsScratch(slug))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    internal static async Task<IReadOnlyList<string>> FromRowsAsync(
        IDocumentStore store, string distinctTenantIdsSql, CancellationToken ct, DateTimeOffset? now = null,
        int? commandTimeout = null)
    {
        var partitions = new List<string>();

        await using var conn = store.Storage.Database.CreateConnection();
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = distinctTenantIdsSql;
        cmd.CommandTimeout = commandTimeout ?? cmd.CommandTimeout;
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
