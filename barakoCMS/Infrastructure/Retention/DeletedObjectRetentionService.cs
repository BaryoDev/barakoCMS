using barakoCMS.Features.Connectors;
using barakoCMS.Features.Queries;
using barakoCMS.Features.Requests;
using barakoCMS.Features.Roles;
using barakoCMS.Features.UserGroups;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>
/// Erases the admin objects that were deleted longer ago than <c>Retention:DeletedObjectDays</c>:
/// roles, user groups, saved queries, connectors with their secrets, and request definitions.
/// </summary>
/// <remarks>
/// A delete of one of these only marks the object, and nothing removed it. This is the timed purge
/// the delete window leads to. Each object is erased through the same code its erase route runs,
/// with the same lock and the same audit row, <c>&lt;type&gt;.erased</c> with the reason
/// "retention window", so the sweep is not a second and weaker delete.
///
/// Zero or less turns the sweep off and keeps every deleted object until someone erases it, the
/// reading every retention window here settled on: "0 days" also reads as "erase now", and keeping
/// is the direction a mistake can be recovered from. A live object is never read as due, whatever
/// its history, because the sweep selects on the deleted mark and reads it again under the lock.
///
/// Roles are stored once for the deployment, so they get one pass of their own. The other four are
/// tenant documents and are swept in each tenant's partition, a batch at a time: at most
/// <see cref="BatchSize"/> of each type per tenant per pass, oldest first, and the rest wait for the
/// next pass. The retention primitive reads a window per tenant, and this one is the same for every
/// tenant, since no tenant setting for it exists.
///
/// A site upgrading to this had deleted objects kept forever, and a window that started counting at
/// each object's old delete date would erase them within minutes of the first boot. So the first
/// start with the sweep on writes a marker, and an object is erased only when the later of its delete
/// date and that marker is a full window old. Turning the sweep off removes the marker, so turning it
/// back on starts a full window again: the other reading would let a sweep that had been off for a
/// year erase everything on the first pass after it came back.
/// </remarks>
internal sealed class DeletedObjectRetentionService(
    IDocumentStore store,
    IConfiguration config,
    ILogger<DeletedObjectRetentionService> logger) : BackgroundService
{
    public const string DaysKey = "Retention:DeletedObjectDays";
    public const int DefaultDays = 30;

    /// <summary>
    /// The largest window used, about a hundred years, so a huge setting cannot overflow the date
    /// arithmetic. It is a window nothing outlives, so it errs on the side of keeping.
    /// </summary>
    public const int MaxDays = 36500;

    /// <summary>The system setting that holds when the sweep was first on, one row for the deployment.</summary>
    public const string EnabledAtKey = "Retention:DeletedObjectsEnabledAt";

    private static readonly Guid EnabledAtId = Guid.Parse("8f4f3c1e-5d0a-4b6e-9a57-2c1d6a0e7b31");

    /// <summary>Objects of one type erased per tenant per pass, matching the other retention services.</summary>
    public const int BatchSize = 500;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    /// <summary>Held while one node sweeps the tenant documents. Not another sweep's key.</summary>
    private const long TenantLockKey = 8_242_026_005L;

    /// <summary>Held while one node sweeps the roles.</summary>
    private const long RoleLockKey = 8_242_026_006L;

    private const string PartitionsWithDeletedSql =
        "select tenant_id from public.mt_doc_usergroup where data ->> 'DeletedAt' is not null "
      + "union select tenant_id from public.mt_doc_query_definitions where data ->> 'DeletedAt' is not null "
      + "union select tenant_id from public.mt_doc_connectors where data ->> 'DeletedAt' is not null "
      + "union select tenant_id from public.mt_doc_request_definitions where data ->> 'DeletedAt' is not null";

    /// <summary>The window in days. Zero or less means the sweep is off.</summary>
    public int Days => Math.Min(ReadDays(config), MaxDays);

    internal static int ReadDays(IConfiguration config) => config.GetValue(DaysKey, DefaultDays);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (Days <= 0)
            {
                await EnsureEnabledAtAsync(Days, DateTimeOffset.UtcNow, stoppingToken);
                logger.LogInformation(
                    "{Key} is zero or less, so deleted roles, user groups, queries, connectors and requests are kept until someone erases them.",
                    DaysKey);
                return;
            }

            var started = DateTimeOffset.UtcNow;
            await LogStartupAsync(Days, started, await EnsureEnabledAtAsync(Days, started, stoppingToken), stoppingToken);
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            // The marker could not be read or written. Nothing is erased without it, so the loop does
            // not start, and the next start tries again.
            logger.LogError(ex, "Could not start the deleted object retention sweep");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during the deleted object retention sweep");
            }

            try
            {
                await Task.Delay(SweepInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>One pass over every tenant and the roles, with the configured window.</summary>
    /// <returns>How many objects were erased.</returns>
    public async Task<int> SweepAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var days = Days;
        var enabledAt = await EnsureEnabledAtAsync(days, nowUtc, ct);

        return await SweepAsync(nowUtc, days, BatchSize, PartitionsWithDeletedSql, ct, enabledAt);
    }

    /// <summary>
    /// One pass with the window, the batch size and the partition list named, so a test can drive it
    /// without the timer and against its own tenants. Nothing is erased until the window has passed
    /// since <paramref name="enabledAt"/>, when there is one.
    /// </summary>
    internal async Task<int> SweepAsync(
        DateTimeOffset nowUtc, int days, int batchSize, string partitionsSql, CancellationToken ct,
        DateTimeOffset? enabledAt = null)
    {
        if (enabledAt is { } first && Window(days) is { } window && first + window > nowUtc)
        {
            return 0;
        }

        var tenants = await RetentionSweeper.TrySweepAllTenantsAsync(
            store, config, TenantLockKey, partitionsSql, TenantDeclarations(days, batchSize),
            nowUtc, logger, "Deleted object", ct);

        var roles = await RetentionSweeper.TrySweepGlobalAsync(
            store, config, RoleLockKey, [RoleDeclaration(days, batchSize)], nowUtc, logger, "Deleted role", ct);

        return tenants.Removed + roles.Removed;
    }

    /// <summary>
    /// The time the sweep was first on. Written once, on the first call with a window; removed by a
    /// call with the sweep off, so turning it back on starts a full window again.
    /// </summary>
    internal async Task<DateTimeOffset?> EnsureEnabledAtAsync(int days, DateTimeOffset nowUtc, CancellationToken ct)
    {
        await using var session = store.LightweightSession();
        var stored = await session.LoadAsync<SystemSetting>(EnabledAtId, ct);

        if (days <= 0)
        {
            if (stored is not null)
            {
                session.Delete(stored);
                await session.SaveChangesAsync(ct);
            }

            return null;
        }

        if (stored is not null
            && DateTimeOffset.TryParse(stored.Value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var at))
        {
            return at;
        }

        // Absent, or a value nobody can read: counted from now, which keeps things longer.
        session.Store(new SystemSetting
        {
            Id = EnabledAtId,
            Key = EnabledAtKey,
            Value = nowUtc.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Description = "When the deleted object sweep was first on. Nothing is erased until a window has passed since.",
            Category = SettingCategory.System,
            UpdatedAt = DateTime.UtcNow,
        });
        await session.SaveChangesAsync(ct);
        return nowUtc;
    }

    /// <summary>
    /// Says at start how many deleted objects are already past the window and when they go, so an
    /// operator who upgraded sees it in the log before anything is erased. Informational: a failure
    /// to count is logged and does not stop the sweep.
    /// </summary>
    private async Task LogStartupAsync(int days, DateTimeOffset nowUtc, DateTimeOffset? enabledAt, CancellationToken ct)
    {
        try
        {
            var cutoff = nowUtc.UtcDateTime.AddDays(-days);
            await using var session = store.QuerySession();
            var roles = await session.Query<Role>().CountAsync(r => r.DeletedAt != null && r.DeletedAt < cutoff, ct);
            var groups = await session.Query<UserGroup>().CountAsync(g => g.AnyTenant() && g.DeletedAt != null && g.DeletedAt < cutoff, ct);
            var queries = await session.Query<QueryDefinition>().CountAsync(q => q.AnyTenant() && q.DeletedAt != null && q.DeletedAt < cutoff, ct);
            var connectors = await session.Query<Connector>().CountAsync(c => c.AnyTenant() && c.DeletedAt != null && c.DeletedAt < cutoff, ct);
            var requests = await session.Query<RequestDefinition>().CountAsync(r => r.AnyTenant() && r.DeletedAt != null && r.DeletedAt < cutoff, ct);

            logger.LogInformation(
                "Deleted object retention is on with a window of {Days} days, first on at {EnabledAt:u}. Nothing is erased before {FirstErase:u}. "
              + "Already past the window and erased from then on: {Roles} roles, {Groups} user groups, {Queries} saved queries, "
              + "{Connectors} connectors, {Requests} request definitions. Set {Key} to 0 to keep every deleted object.",
                days, enabledAt, enabledAt + TimeSpan.FromDays(days), roles, groups, queries, connectors, requests, DaysKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not count the deleted objects already past the window");
        }
    }

    private static TimeSpan? Window(int days) => days <= 0 ? null : TimeSpan.FromDays(Math.Min(days, MaxDays));

    internal IReadOnlyList<RetentionDeclaration> TenantDeclarations(int days, int batchSize)
    {
        Func<string, TimeSpan?> window = _ => Window(days);

        return
        [
            new DeletedObjectDeclaration<UserGroup>(
                store, logger, "user groups", window, batchSize,
                g => g.DeletedAt != null,
                cutoff => g => g.DeletedAt != null && g.DeletedAt < cutoff,
                g => g.DeletedAt, g => g.Id,
                (session, group, ct) => DeletedObjectLock.TakeAsync(session, DeletedObjectLock.GroupKey(group.Id), ct),
                (session, tenantId, group, ct) => UserGroupErasure.QueueEraseAsync(
                    session, TenantScopes.SlugFor(tenantId), group, null, RetentionActor.Name, RetentionActor.Reason, ct)),

            new DeletedObjectDeclaration<QueryDefinition>(
                store, logger, "saved queries", window, batchSize,
                q => q.DeletedAt != null,
                cutoff => q => q.DeletedAt != null && q.DeletedAt < cutoff,
                q => q.DeletedAt, q => q.Id,
                (session, query, ct) => DeletedObjectLock.TakeAsync(session, DeletedObjectLock.QueryKey(session.TenantId, query.Slug), ct),
                (session, tenantId, query, ct) => QueryErasure.QueueEraseAsync(
                    session, TenantScopes.SlugFor(tenantId), query, null, RetentionActor.Name, RetentionActor.Reason, ct)),

            new DeletedObjectDeclaration<Connector>(
                store, logger, "connectors", window, batchSize,
                c => c.DeletedAt != null,
                cutoff => c => c.DeletedAt != null && c.DeletedAt < cutoff,
                c => c.DeletedAt, c => c.Id,
                (session, connector, ct) => ConnectorLock.TakeAsync(session, connector.Slug, ct),
                (session, tenantId, connector, ct) => ConnectorErasure.EraseAsync(
                    session, TenantScopes.SlugFor(tenantId), connector, RetentionActor.Principal, RetentionActor.Reason, ct)),

            new DeletedObjectDeclaration<RequestDefinition>(
                store, logger, "request definitions", window, batchSize,
                r => r.DeletedAt != null,
                cutoff => r => r.DeletedAt != null && r.DeletedAt < cutoff,
                r => r.DeletedAt, r => r.Id,
                (session, request, ct) => RequestLock.TakeAsync(session, request.Slug, ct),
                (session, tenantId, request, ct) => RequestErasure.EraseAsync(
                    session, TenantScopes.SlugFor(tenantId), request, RetentionActor.Principal, RetentionActor.Reason, ct)),
        ];
    }

    internal RetentionDeclaration RoleDeclaration(int days, int batchSize) =>
        new DeletedObjectDeclaration<Role>(
            store, logger, "roles", _ => Window(days), batchSize,
            r => r.DeletedAt != null,
            cutoff => r => r.DeletedAt != null && r.DeletedAt < cutoff,
            r => r.DeletedAt, r => r.Id,
            (session, role, ct) => DeletedObjectLock.TakeAsync(session, DeletedObjectLock.RoleKey(role.Id), ct),
            // A tenant's role is audited under its owner, and a platform role under the default tenant.
            (session, _, role, ct) => RoleErasure.QueueEraseAsync(
                session, RoleScope.OwnerOf(role) ?? Tenant.DefaultSlug, role, null, RetentionActor.Name, RetentionActor.Reason, ct));
}
