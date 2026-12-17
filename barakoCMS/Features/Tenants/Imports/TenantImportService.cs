using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Jobs;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

internal enum TenantImportCreateKind
{
    Created,

    /// <summary>The handle has a tenant that is not a finished tombstone, or another claim took it first. A 409.</summary>
    Taken,

    /// <summary>An erase of the handle is under way. A 409.</summary>
    BeingErased,
}

internal sealed record TenantImportCreateResult(TenantImportCreateKind Kind, TenantImportJob? Job)
{
    public static TenantImportCreateResult Refused(TenantImportCreateKind kind) => new(kind, null);
}

internal enum TenantImportCancelKind
{
    /// <summary>The job was queued or running and is now Cancelled.</summary>
    Cancelled,

    /// <summary>The handle has no such job.</summary>
    NotFound,

    /// <summary>The job had finished, failed or been cancelled already. Its record is left as it was.</summary>
    Final,

    /// <summary>The job kept changing under the cancel. Nothing was cancelled.</summary>
    Busy,
}

internal sealed record TenantImportCancelResult(TenantImportCancelKind Kind, TenantImportJob? Job);

/// <summary>
/// Creates, reads and queues tenant imports. Every read and write of a job names the handle's partition, so an id from
/// another handle finds nothing. Mirrors <c>TenantExportService</c>.
/// </summary>
internal sealed class TenantImportService(
    IDocumentStore store,
    ITenantDomainSource domains,
    TimeProvider clock,
    ILogger<TenantImportService> logger)
{
    /// <summary>The unique index Marten builds on <c>Tenant.Slug</c> (see the schema in ServiceCollectionExtensions).</summary>
    private const string SlugIndex = "mt_doc_tenants_uidx_slug";

    /// <summary>How long a queued run waits to be picked up before the queue drops it.</summary>
    private static readonly TimeSpan QueueLifetime = TimeSpan.FromHours(24);

    /// <summary>Tests only: false stores the job without queueing its run, so a test drives the runner itself and nothing else works on the job meanwhile.</summary>
    internal bool EnqueueRuns { get; set; } = true;

    /// <summary>Tests only: runs after the claim, the job and the queued run are staged and before they are saved, so a test can fail there.</summary>
    internal Func<Task>? BeforeCreateSave { get; set; }

    /// <summary>Tests only: runs after <see cref="CancelAsync"/> has staged its write and before it saves, so a test can write the job in that window.</summary>
    internal Func<Task>? BeforeCancelSave { get; set; }

    /// <summary>Tests only: runs after <see cref="QueueAsync"/> has staged its write and before it saves, so a test can cancel in that window.</summary>
    internal Func<Task>? BeforeQueueWrite { get; set; }

    /// <summary>
    /// Claims the handle and stores the job, its first queued run and the <c>tenant.import.requested</c> audit row in one
    /// save. The caller holds the handle's erase lock and the deployment's start lock, and has seen an accepted plan.
    /// </summary>
    /// <remarks>
    /// The tenant row is stored Suspended, which nothing serves. A tombstone of an erased tenant is replaced and its row id
    /// is kept, so the save writes over it. The row, the job and the queued run commit together: a failure before the
    /// save leaves no row and no job. The unique index on the handle settles a race between two claims.
    /// </remarks>
    public async Task<TenantImportCreateResult> CreateAsync(
        string handle, string file, bool enableWorkflows, TenantImportPlanned planned, Guid requestedBy, string? requestedByName,
        CancellationToken ct, bool importMembers = false)
    {
        if (planned is not { Accepted: true, Manifest: { } manifest, ManifestSha256: { } sha })
        {
            throw new ArgumentException("An import is created from an accepted plan.", nameof(planned));
        }

        await using var registry = store.QuerySession();
        var existing = await registry.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == handle, ct);
        if (existing is { Erasure: not null } && (existing.Status != TenantStatus.Erased || existing.Erasure.CompletedAt is null))
        {
            return TenantImportCreateResult.Refused(TenantImportCreateKind.BeingErased);
        }

        if (existing is not null && existing.Status != TenantStatus.Erased)
        {
            return TenantImportCreateResult.Refused(TenantImportCreateKind.Taken);
        }

        var name = TenantImportPlanner.Clean(manifest.TenantName).Trim();
        var tenant = new Tenant
        {
            Id = existing?.Id ?? Guid.NewGuid(),
            Slug = handle,
            Name = name.Length == 0 ? handle : name,
            Status = TenantStatus.Suspended,
        };
        var job = NewJob(file, (enableWorkflows, importMembers), planned, manifest, sha, tenant.Id, requestedBy, requestedByName);

        await using var session = store.LightweightSession(TenantScopes.TenantIdFor(handle));
        session.Store(tenant);
        session.Store(job);
        await TenantImportRunner.RecordAsync(session, job, TenantImportRunner.RequestedAction, requestedBy, requestedByName, ct);
        if (EnqueueRuns)
        {
            await QueueOnAsync(session, handle, job.Id, null, ct);
        }

        if (BeforeCreateSave is { } hook)
        {
            await hook();
        }

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception e) when (IsSlugViolation(e))
        {
            return TenantImportCreateResult.Refused(TenantImportCreateKind.Taken);
        }

        domains.Invalidate();
        logger.LogInformation("Tenant import {JobId} claimed {Handle} ({Name})", job.Id, handle, tenant.Name);
        return new TenantImportCreateResult(TenantImportCreateKind.Created, job);
    }

    private TenantImportJob NewJob(
        string file, (bool EnableWorkflows, bool ImportMembers) options, TenantImportPlanned planned, TenantImportManifest manifest,
        string manifestSha256, Guid tenantRowId, Guid requestedBy, string? requestedByName)
    {
        var now = clock.GetUtcNow();
        var job = new TenantImportJob
        {
            Id = Guid.NewGuid(),
            RequestedBy = requestedBy,
            RequestedByName = requestedByName is null ? null : TenantImportPlanner.Clean(requestedByName),
            File = file,
            ManifestSha256 = manifestSha256,
            ArchiveBytes = planned.ArchiveBytes,
            TenantRowId = tenantRowId,
            EnableWorkflows = options.EnableWorkflows,
            ImportMembers = options.ImportMembers,
            Consistent = planned.Plan.Consistent,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // The sources are fixed here, in an order that does not depend on the archive, so a part list is the same on every run.
        var byName = planned.Plan.WillImport.ToDictionary(s => s.Source, StringComparer.Ordinal);
        foreach (var name in TenantImportOrder.Sort(byName.Keys))
        {
            var write = byName[name];
            var source = manifest.Sources.First(s => s.Name == write.Source);
            job.Sources.Add(new TenantImportSourceProgress
            {
                Name = write.Source,
                DocumentType = source.DocumentType,
                Total = source.Rows ?? 0,
                PartsTotal = source.Parts.Count,
            });
        }

        job.WillSkip.AddRange(planned.Plan.WillSkip.Select(s => new TenantImportSkip { Source = s.Source, Rows = s.Rows, Reason = s.Reason }));
        return job;
    }

    private static bool IsSlugViolation(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException { SqlState: "23505", ConstraintName: SlugIndex })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The job of the handle, or null. A job of another handle is never found, because the session is the handle's.</summary>
    public async Task<TenantImportJob?> FindAsync(string slug, Guid jobId, CancellationToken ct)
    {
        await using var session = store.QuerySession(TenantScopes.TenantIdFor(slug));
        return await session.LoadAsync<TenantImportJob>(jobId, ct);
    }

    /// <summary>
    /// Cancels a queued or running job of the handle and writes <c>tenant.import.cancelled</c> in the same save, as the person who cancelled and not the one who started the import. A queued or
    /// running job is cancelled whether or not its queue record still exists, because the job is the whole record of
    /// the import and a run that meets a final job ends at once. The handle stays Suspended with what was written.
    /// </summary>
    /// <remarks>
    /// The job is loaded in the session that writes, so the save is checked against the version the load saw. A run that
    /// committed a chunk in between makes the save fail, and the job is read again and cancelled over that chunk: the cancel
    /// wins, and a run's own save then finds a Cancelled job and ends quietly.
    /// </remarks>
    public async Task<TenantImportCancelResult> CancelAsync(string slug, Guid jobId, Guid actorId, string? actorName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
            var job = await session.LoadAsync<TenantImportJob>(jobId, ct);
            if (job is null)
            {
                return new(TenantImportCancelKind.NotFound, null);
            }

            if (job.IsFinal())
            {
                return new(TenantImportCancelKind.Final, job);
            }

            var now = clock.GetUtcNow();
            job.State = TenantImportState.Cancelled;
            job.Message = TenantImportMessages.Stopped(TenantImportMessages.Cancelled);
            job.FinishedAt = now;
            job.UpdatedAt = now;
            session.Store(job);
            await TenantImportRunner.RecordAsync(session, job, TenantImportRunner.CancelledAction, actorId == Guid.Empty ? null : actorId, actorName, ct);
            if (BeforeCancelSave is { } hook)
            {
                await hook();
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return new(TenantImportCancelKind.Cancelled, job);
            }
            catch (Exception e) when (IsLostRace(e))
            {
                // A run or another cancel saved after the read. Read the job again: a finished one answers Final.
            }
        }

        return new(TenantImportCancelKind.Busy, null);
    }

    /// <summary>
    /// A save that lost to another write of the same job: the job's version moved, or the other cancel already stored the
    /// audit row with the same id. Marten reports the two together as an aggregate, and a lone duplicate id is the same race.
    /// </summary>
    private static bool IsLostRace(Exception e) =>
        ConcurrencyConflict.Is(e)
        || e.GetType().Name == "DocumentAlreadyExistsException"
        || e is Npgsql.PostgresException { SqlState: "23505" }
        || e is AggregateException { InnerExceptions.Count: > 0 } many && many.InnerExceptions.All(IsLostRace);

    /// <summary>
    /// Queues another run of a job that has work left, and clears the count of failed runs in the same save. The queue
    /// counts attempts per run it holds, and this starts a new one, so the count starts again with it.
    /// </summary>
    /// <remarks>
    /// The job mapping is optimistic and a session remembers the version of each document it loads, so storing the job
    /// that this session loaded is refused when the job was written after the load. The load has to be in the session that
    /// writes. A refused save holds neither the clearing nor the queued run. The job is read again, and a job that is
    /// cancelled, finished or gone is left as it is and nothing is queued. A cancel that lands after the job was read and
    /// with no count to clear (so nothing stored and nothing checked) can still leave a queued run behind. It ends at
    /// once, because the run reads the job first and stops on a final one.
    /// </remarks>
    public async Task QueueAsync(string slug, Guid jobId, TimeSpan? delay, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(slug));
            var job = await session.LoadAsync<TenantImportJob>(jobId, ct);
            if (job is null || job.IsFinal())
            {
                return;
            }

            if (job.FailedRuns > 0)
            {
                job.FailedRuns = 0;
                session.Store(job);
            }

            await QueueOnAsync(session, slug, jobId, delay, ct);
            if (BeforeQueueWrite is { } hook)
            {
                await hook();
            }

            try
            {
                await session.SaveChangesAsync(ct);
                return;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e) && attempt < 2)
            {
                // The job was written after it was read. Read it again: a cancel ends this, anything else is retried.
            }
        }
    }

    private static async Task QueueOnAsync(IDocumentSession session, string slug, Guid jobId, TimeSpan? delay, CancellationToken ct)
    {
        using (JobEnqueue.On(session))
        {
            await new TenantImportCommand { TenantId = TenantScopes.TenantIdFor(slug), JobId = jobId }.QueueJobAsync(
                delay is { } wait ? DateTime.UtcNow.Add(wait) : null, DateTime.UtcNow.Add(QueueLifetime), ct);
        }
    }
}
