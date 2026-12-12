using System.Security.Claims;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using Marten;
using Microsoft.Extensions.Logging;

namespace BarakoCMS.Import;

/// <summary>
/// Keeping an analyzed sheet and finding it again. Both routes go through here, so what makes an id
/// answer 404 is written once.
/// </summary>
internal static class SheetKeeper
{
    /// <summary>How long a kept sheet can be imported. Past it the id answers as if it never existed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private const int MaxFileNameLength = 255;

    /// <summary>
    /// The user a kept sheet would belong to. False for a caller with no user id, such as a key bound
    /// to a service principal: the import loads a user, so such a caller could never use the id.
    /// </summary>
    public static bool TryOwner(ClaimsPrincipal caller, out Guid owner) =>
        caller.TryGetUserId(out owner) && owner != Guid.Empty;

    /// <summary>
    /// The name cut to the stored length, keeping the extension, which is what tells the parser CSV
    /// from xlsx. The stem is what gives way.
    /// </summary>
    public static string BoundName(string fileName)
    {
        if (fileName.Length <= MaxFileNameLength)
            return fileName;

        var extension = Path.GetExtension(fileName);
        if (extension.Length is 0 or > 16)
            return fileName[..MaxFileNameLength];

        return fileName[..(MaxFileNameLength - extension.Length)] + extension;
    }

    /// <summary>
    /// Stores the sheet in <paramref name="tenantId"/> and commits, or returns null when it is not kept:
    /// keeping it would pass a limit of the tenant or the deployment, a lock stayed busy for longer than
    /// <see cref="SheetBudget.LockWait"/>, or, with the database enforcing the tenant filter, the tenant
    /// has no registry entry. The limits are the tenant's
    /// <paramref name="maxPerTenant"/> unexpired sheets, <see cref="SheetBudget.PerTenantBytes"/> for
    /// the sheet's bytes added to what the tenant holds, and <see cref="SheetBudget.PerDeploymentBytes"/>
    /// for them added to what every tenant holds. Null evicts nothing, and analyze answers it with the
    /// preview and no sheet id. The owner keeps at most <paramref name="maxPerOwner"/>: the oldest go
    /// first, so a loop of analyze calls cannot fill the table with files nobody imports.
    /// </summary>
    public static async Task<StoredSheet?> KeepAsync(
        IDocumentStore store, string tenantId, Guid owner, string fileName, byte[] content,
        int maxPerOwner, int maxPerTenant, SheetBudget budget, DateTimeOffset now, CancellationToken ct,
        ILogger? logger = null)
    {
        // Read before a transaction or a lock is held: it opens a session of its own. The default
        // partition is in it, so it counts as registered.
        var others = TenantPartitions.Enforced(budget.Configuration)
            ? await TenantPartitions.FromRegistryAsync(store, ct)
            : [];

        // With the tenant filter enforced, the deployment sum reaches only registered tenants, so a
        // sheet kept under a slug with no Tenant document would never be counted by anyone.
        if (TenantPartitions.Enforced(budget.Configuration) && !others.Contains(tenantId))
        {
            logger?.LogInformation(
                "The analyzed sheet was not kept: tenant {Tenant} has no registry entry, and with the database enforcing the tenant filter the deployment budget could not count its sheets, so the preview has no sheet id.",
                tenantId);
            return null;
        }

        try
        {
            return await KeepLockedAsync(
                store, tenantId, owner, fileName, content, maxPerOwner, maxPerTenant, budget, others, now, ct);
        }
        catch (Exception ex) when (IsLockTimeout(ex))
        {
            logger?.LogInformation(
                "The analyzed sheet was not kept: a lock was busy for over {Seconds} seconds, so the preview has no sheet id.",
                budget.LockWait.TotalSeconds);
            return null;
        }
    }

    /// <remarks>
    /// Counting and then inserting is a race between two analyzes, so the whole of it runs in one
    /// transaction holding transaction-scoped advisory locks. The tenant's lock covers its count and
    /// its bytes. The deployment's lock is taken after it, and only once the tenant's limits pass, so a
    /// tenant over its own limit never waits on the others. Every keep takes them in that order, so
    /// two keeps cannot wait on each other, and a wait ends at <c>lock_timeout</c> instead of
    /// holding a connection for as long as the holder does. Both are released at the commit or the
    /// rollback, and are held for a count, a sum and an insert, not for the parse. Nothing here opens
    /// another session while a lock is held: the whole of it, the sums of the other tenants included,
    /// runs on this session's connection. A session of its own, so a refusal rolls back whatever was
    /// queued.
    ///
    /// Sheets a background job holds count toward every limit, since their bytes are still stored, and
    /// are never evicted: the eviction below skips them, and a budget refusal evicts nothing.
    /// </remarks>
    private static async Task<StoredSheet?> KeepLockedAsync(
        IDocumentStore store, string tenantId, Guid owner, string fileName, byte[] content,
        int maxPerOwner, int maxPerTenant, SheetBudget budget, IReadOnlyList<string> others,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenantId);
        await session.BeginTransactionAsync(ct);
        await SetAsync(session, "lock_timeout", ((long)budget.LockWait.TotalMilliseconds).ToString(), ct);
        await LockAsync(session, $"import-sheets:{tenantId}", ct);

        var size = content.LongLength;
        if (await session.Query<StoredSheet>().CountAsync(s => s.ExpiresAt > now, ct) >= maxPerTenant)
            return null;

        var tenantBytes = await HeldBytesAsync(session, tenantId, now, ct);
        if (tenantBytes + size > budget.PerTenantBytes)
            return null;

        await LockAsync(session, DeploymentLockKey, ct);
        var deploymentBytes = TenantPartitions.Enforced(budget.Configuration)
            ? tenantBytes + await HeldByOthersAsync(session, tenantId, others, now, ct)
            : await HeldBytesAsync(session, null, now, ct);
        if (deploymentBytes + size > budget.PerDeploymentBytes)
            return null;

        var sheet = new StoredSheet
        {
            Id = Guid.NewGuid(),
            OwnerUserId = owner,
            FileName = BoundName(fileName),
            Content = content,
            SizeBytes = size,
            CreatedAt = now,
            ExpiresAt = now + Lifetime,
        };

        foreach (var id in await EvictableAsync(session, owner, maxPerOwner, ct))
            session.Delete<StoredSheet>(id);

        session.Store(sheet);
        await session.SaveChangesAsync(ct);
        return sheet;
    }

    /// <summary>
    /// Ids of the owner's oldest sheets beyond what the owner may keep, without a job, and only those
    /// that can be locked at once: a sheet an inline import is claiming holds its row lock, and
    /// waiting for it would hold the deployment lock for the whole of <c>lock_timeout</c>. A busy sheet
    /// is skipped and stays, so the owner may hold one more than the limit until the next keep. Ids only,
    /// so the bytes of the sheets being replaced are not read. The order and the filter are the ones of
    /// the owner and creation index.
    /// </summary>
    private static async Task<List<Guid>> EvictableAsync(
        IDocumentSession session, Guid owner, int maxPerOwner, CancellationToken ct)
    {
        var schema = session.DocumentStore.Options.DatabaseSchemaName;
        var ids = await session.AdvancedSql.QueryAsync<string>(
            $"select id::text from {schema}.mt_doc_import_stored_sheets "
          + "where tenant_id = ? and CAST(data ->> 'OwnerUserId' as uuid) = ? and data ->> 'JobId' is null "
          + $"order by {schema}.mt_immutable_timestamptz(data ->> 'CreatedAt') desc offset ? for update skip locked",
            ct, session.TenantId, owner, (long)Math.Max(maxPerOwner - 1, 0));
        return ids.Select(Guid.Parse).ToList();
    }

    internal const string DeploymentLockKey = "import-sheets:*deployment*";

    /// <summary>Sets a setting for this transaction only.</summary>
    private static Task SetAsync(IDocumentSession session, string name, string value, CancellationToken ct) =>
        session.QueryAsync<int>("select count(*)::int from (select set_config(?, ?, true)) s", ct, name, value);

    private static Task LockAsync(IDocumentSession session, string key, CancellationToken ct) =>
        session.QueryAsync<int>(
            "select count(*)::int from (select pg_advisory_xact_lock(hashtextextended(?, 0))) held", ct, key);

    /// <summary>The wait for a lock ended at <c>lock_timeout</c> (lock_not_available).</summary>
    private static bool IsLockTimeout(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.LockNotAvailable })
                return true;
        }

        return false;
    }

    /// <summary>
    /// Bytes of unexpired sheets in <paramref name="tenantId"/>, or in every tenant when it is null,
    /// summed from the <c>size_bytes</c> column and filtered on <c>expires_at</c>. Neither reads the
    /// data column, which holds the file. The answer is one number: no row of any sheet comes back. A
    /// row with no <c>expires_at</c> (a table altered where the migration could not fill it in) is not
    /// counted, and the sweep removes it once its document says it has expired.
    /// </summary>
    private static async Task<long> HeldBytesAsync(
        IDocumentSession session, string? tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var sql = SumSql(session.DocumentStore.Options.DatabaseSchemaName, tenantId is not null, "?", "?");
        var total = tenantId is null
            ? await session.QueryAsync<long>(sql, ct, now.ToUniversalTime())
            : await session.QueryAsync<long>(sql, ct, now.ToUniversalTime(), tenantId);
        return total.Single();
    }

    private static string SumSql(string schema, bool forTenant, string nowParameter, string tenantParameter) =>
        $"select coalesce(sum(size_bytes), 0)::bigint from {schema}.mt_doc_import_stored_sheets where expires_at > {nowParameter}"
        + (forTenant ? $" and tenant_id = {tenantParameter}" : string.Empty);

    /// <summary>
    /// Bytes of unexpired sheets in <paramref name="others"/>, each tenant's own, for a database that
    /// enforces the tenant filter. There a session sees only the rows of the tenant it was opened for,
    /// because the policy compares <c>tenant_id</c> with <c>app.tenant_id</c>. No other read is free of
    /// the policy: the app role owns the tables and the policy is forced on the owner, so a definer
    /// function would be filtered too. So the sum stays on the connection that holds the lock, and
    /// the setting is changed for the transaction between tenants and put back for this one at the
    /// end. It costs two commands a tenant in one batch on that connection, and a tenant that holds sheets
    /// and has no registry entry is not reached, as for the sweep.
    /// </summary>
    private static async Task<long> HeldByOthersAsync(
        IDocumentSession session, string tenantId, IReadOnlyList<string> others, DateTimeOffset now, CancellationToken ct)
    {
        // One batch, so the lock is held for one round trip and not for two a tenant. Npgsql runs a
        // command on a connection inside that connection's open transaction, whether or not the
        // command names it, and this connection is the one the session began its transaction on, so
        // the batch is inside it and the transaction-local settings below end with it.
        // Marten sets app.tenant_id once, when it opens the connection, and does not set it again for
        // each command, so a setting changed here holds until it is changed back.
        var schema = session.DocumentStore.Options.DatabaseSchemaName;
        var remaining = others.Where(o => o != tenantId).ToList();
        await using var batch = new Npgsql.NpgsqlBatch((Npgsql.NpgsqlConnection)await session.GetConnectionAsync(ct));
        foreach (var other in remaining)
        {
            batch.BatchCommands.Add(Command("select set_config('app.tenant_id', @tenant, true)", ("tenant", other)));
            batch.BatchCommands.Add(Command(
                SumSql(schema, true, "@now", "@tenant"), ("tenant", other), ("now", now.ToUniversalTime())));
        }

        batch.BatchCommands.Add(Command("select set_config('app.tenant_id', @tenant, true)", ("tenant", tenantId)));

        long total = 0;
        await using var reader = await batch.ExecuteReaderAsync(ct);
        foreach (var _ in remaining)
        {
            await reader.NextResultAsync(ct);
            await reader.ReadAsync(ct);
            total += reader.GetInt64(0);
            await reader.NextResultAsync(ct);
        }

        return total;
    }

    private static Npgsql.NpgsqlBatchCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = new Npgsql.NpgsqlBatchCommand(sql);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);

        return command;
    }

    /// <summary>
    /// The caller's own unexpired sheet in the session's tenant, or null. An unknown id, one that is
    /// not a guid, another tenant's, another user's, an expired one and one a background import has
    /// taken all come back the same, so a caller cannot tell which of them it holds.
    /// </summary>
    public static async Task<StoredSheet?> FindAsync(
        IQuerySession session, string? id, Guid owner, DateTimeOffset now, CancellationToken ct)
    {
        if (!Guid.TryParse(id, out var sheetId))
            return null;

        var sheet = await session.LoadAsync<StoredSheet>(sheetId, ct);
        return sheet is not null && sheet.OwnerUserId == owner && sheet.ExpiresAt > now && sheet.JobId is null
            ? sheet
            : null;
    }

    /// <summary>
    /// Hands the sheet to the background job in the session's own transaction and says whether this
    /// call did. It commits with the job and its queue entry, or not at all. The update takes the row
    /// lock: a second request naming the same id waits for the first to commit, finds the sheet taken
    /// and gets false, so only one job reads a sheet.
    /// </summary>
    public static async Task<bool> AttachAsync(IDocumentSession session, Guid sheetId, Guid jobId, CancellationToken ct)
    {
        await session.BeginTransactionAsync(ct);
        var table = $"{session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets";
        var attached = await session.QueryAsync<int>(
            $"with taken as (update {table} set data = jsonb_set(data, '{{JobId}}', to_jsonb(?::text)) "
          + "where tenant_id = ? and id = ? and data ->> 'JobId' is null returning 1) select count(*)::int from taken",
            ct, jobId.ToString(), session.TenantId, sheetId);
        return attached.Count == 1 && attached[0] == 1;
    }

    /// <summary>
    /// Deletes the sheet in the session's own transaction and says whether this call deleted it. Run
    /// inside the import's batch, so the delete commits with the rows or rolls back with them. The
    /// delete takes the row lock: a second run naming the same id waits for the first to finish and
    /// then finds nothing, so only one of two runs imports, and a run that fails leaves the file. A sheet
    /// a background job holds is not taken: the job deletes it when it ends.
    /// </summary>
    public static async Task<bool> ClaimAsync(IDocumentSession session, Guid id, CancellationToken ct)
    {
        var table = $"{session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets";
        var deleted = await session.QueryAsync<int>(
            $"with gone as (delete from {table} where tenant_id = ? and id = ? and data ->> 'JobId' is null returning 1) select count(*)::int from gone",
            ct, session.TenantId, id);
        return deleted.Count == 1 && deleted[0] == 1;
    }
}
