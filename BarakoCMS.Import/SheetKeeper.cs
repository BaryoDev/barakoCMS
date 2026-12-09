using System.Security.Claims;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Modules;
using Marten;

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
    /// Stores the sheet in <paramref name="tenantId"/> and commits, or returns null when keeping it
    /// would pass a limit of the tenant or the deployment: the tenant already holds
    /// <paramref name="maxPerTenant"/> unexpired sheets, or the sheet's bytes added to what the tenant
    /// holds pass <see cref="SheetBudget.PerTenantBytes"/>, or added to what every tenant holds pass
    /// <see cref="SheetBudget.PerDeploymentBytes"/>. Null is a refusal that evicts nothing, and
    /// analyze answers it with the preview and no sheet id. The owner keeps at most
    /// <paramref name="maxPerOwner"/>: the oldest go first, so a loop of analyze calls cannot fill the
    /// table with files nobody imports.
    /// </summary>
    /// <remarks>
    /// Counting and then inserting is a race between two analyzes, so the whole of it runs in one
    /// transaction holding transaction-scoped advisory locks. The tenant's lock covers its count and
    /// its bytes. The deployment's lock is taken after it, and only once the tenant's limits pass, so a
    /// tenant over its own limit never waits on the others. Every keep takes them in that order, so
    /// two keeps cannot wait on each other. Both are released at the commit or the rollback, and are
    /// held for a count, a sum and an insert, not for the parse. A session of its own, so a refusal
    /// rolls back whatever was queued.
    ///
    /// Sheets a background job holds count toward every limit, since their bytes are still stored, and
    /// are never evicted: the eviction below skips them, and a budget refusal evicts nothing.
    /// </remarks>
    public static async Task<StoredSheet?> KeepAsync(
        IDocumentStore store, string tenantId, Guid owner, string fileName, byte[] content,
        int maxPerOwner, int maxPerTenant, SheetBudget budget, DateTimeOffset now, CancellationToken ct)
    {
        await using var session = store.LightweightSession(tenantId);
        await session.BeginTransactionAsync(ct);
        await LockAsync(session, $"import-sheets:{tenantId}", ct);

        var size = content.LongLength;
        if (await session.Query<StoredSheet>().CountAsync(s => s.ExpiresAt > now, ct) >= maxPerTenant)
            return null;

        var tenantBytes = await HeldBytesAsync(session, tenantId, now, ct);
        if (tenantBytes + size > budget.PerTenantBytes)
            return null;

        await LockAsync(session, DeploymentLockKey, ct);
        if (await DeploymentBytesAsync(store, session, tenantId, tenantBytes, budget, now, ct) + size > budget.PerDeploymentBytes)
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

        // Ids only, so the bytes of the sheets being replaced are not read.
        var evicted = await session.Query<StoredSheet>()
            .Where(s => s.OwnerUserId == owner && s.JobId == null)
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => s.Id)
            .Skip(Math.Max(maxPerOwner - 1, 0))
            .ToListAsync(ct);
        foreach (var id in evicted)
            session.Delete<StoredSheet>(id);

        session.Store(sheet);
        await session.SaveChangesAsync(ct);
        return sheet;
    }

    private const string DeploymentLockKey = "import-sheets:*deployment*";

    private static Task LockAsync(IDocumentSession session, string key, CancellationToken ct) =>
        session.QueryAsync<int>(
            "select count(*)::int from (select pg_advisory_xact_lock(hashtextextended(?, 0))) held", ct, key);

    /// <summary>
    /// Bytes of unexpired sheets in <paramref name="tenantId"/>, from the size each sheet recorded
    /// when it was kept. A sheet kept before that reads 0 and is measured by its stored content in the
    /// same query, which is paid only for such rows and only until they expire, within 24 hours. The
    /// answer is one number: no row of any sheet comes back.
    /// </summary>
    private static async Task<long> HeldBytesAsync(
        IDocumentSession session, string? tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var table = $"{session.DocumentStore.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets";
        var sql = "select coalesce(sum(coalesce(nullif((data ->> 'SizeBytes')::bigint, 0), "
                + "octet_length(decode(data ->> 'Content', 'base64')))), 0)::bigint "
                + $"from {table} where (data ->> 'ExpiresAt')::timestamptz > ?"
                + (tenantId is null ? string.Empty : " and tenant_id = ?");
        var total = tenantId is null
            ? await session.QueryAsync<long>(sql, ct, now.ToUniversalTime())
            : await session.QueryAsync<long>(sql, ct, now.ToUniversalTime(), tenantId);
        return total.Single();
    }

    /// <summary>
    /// Bytes of unexpired sheets in every tenant. Without database enforcement of the tenant filter it
    /// is one sum over the table, not scoped to a tenant. With it, a session sees only its own
    /// tenant's rows, so the sum is each registered tenant's own, read through a session of that
    /// tenant, and the keeping tenant's number is the one already read under its lock, passed in. A
    /// tenant that holds rows and has no registry entry is not reached there, as for the sweep.
    /// </summary>
    private static async Task<long> DeploymentBytesAsync(
        IDocumentStore store, IDocumentSession session, string tenantId, long tenantBytes, SheetBudget budget,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!TenantPartitions.Enforced(budget.Configuration))
            return await HeldBytesAsync(session, null, now, ct);

        var total = tenantBytes;
        var table = $"{store.Options.DatabaseSchemaName}.mt_doc_import_stored_sheets";
        foreach (var other in await TenantPartitions.ListAsync(
            store, budget.Configuration, $"select distinct tenant_id from {table}", ct))
        {
            if (other == tenantId)
                continue;

            await using var read = store.LightweightSession(other);
            total += await HeldBytesAsync(read, other, now, ct);
        }

        return total;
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
