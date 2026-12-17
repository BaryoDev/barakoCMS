using barakoCMS.Models;
using barakoCMS.Infrastructure.Multitenancy;
using Marten;

namespace barakoCMS.Features.Tenants.Imports;

internal sealed partial class TenantImportRunner
{
    /// <summary>
    /// Makes the handle live, under the erase lock the run holds, in one transaction: the claimed row (read again) becomes
    /// Active, the requester becomes its administrator, the job becomes Completed and <c>tenant.import.completed</c> is
    /// written once. The save is checked against the job's version, so a cancel that landed first wins and nothing here is
    /// committed. The tenant is Active whatever status the archive had.
    /// </summary>
    private async Task ActivateAsync(Run run, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            if (BeforeActivate is { } before)
            {
                await before();
            }

            await using var session = store.LightweightSession(TenantScopes.TenantIdFor(run.Slug));
            var job = await session.LoadAsync<TenantImportJob>(run.Job.Id, ct);
            if (job is not { State: TenantImportState.Running })
            {
                throw new TenantImportCancelledException();
            }

            var tenant = await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == run.Slug, ct);
            if (tenant is null || tenant.Id != job.TenantRowId || tenant.Status != TenantStatus.Suspended || tenant.Erasure is not null)
            {
                throw new TenantImportStopException(TenantImportMessages.TenantChanged);
            }

            tenant.Status = TenantStatus.Active;
            session.Store(tenant);

            await GrantRequesterAsync(session, job, run.Slug, ct);

            var now = clock.GetUtcNow();
            job.State = TenantImportState.Completed;
            job.Message = null;
            job.FinishedAt = now;
            job.UpdatedAt = now;
            session.Store(job);
            await RecordAsync(session, job, CompletedAction, job.RequestedBy, job.RequestedByName, ct);
            try
            {
                if (BeforeActivateSave is { } hook)
                {
                    await hook();
                }

                await session.SaveChangesAsync(ct);
                break;
            }
            catch (Exception e) when (ConcurrencyConflict.Is(e))
            {
                if (attempt > 0)
                {
                    throw new TenantImportStopException(TenantImportMessages.Conflict);
                }
            }
        }

        // After the commit, so this node's map of handles sees the handle at once.
        domains.Invalidate();
        logger.LogInformation("Tenant import {JobId} completed and {Handle} is live", run.Job.Id, run.Slug);
    }

    /// <summary>
    /// Makes the requester an administrator of the handle, through the only writer of a membership, with a principal built from the
    /// job that grants nothing. Without the members they hold exactly Admin. With them, the archive may have named the requester:
    /// that row keeps the roles and profile the archive gave and gains Admin, and is Active. No row, then Admin alone.
    /// </summary>
    private static async Task GrantRequesterAsync(IDocumentSession session, TenantImportJob job, string slug, CancellationToken ct)
    {
        var details = new Dictionary<string, object> { ["invited"] = false, ["tenantCreated"] = true, ["imported"] = true, ["importJobId"] = job.Id };
        if (job.ImportMembers)
        {
            await Members.Members.GrantAlongsideAsync(session, PrincipalOf(job), job.RequestedBy, slug, SystemRoles.AdminRoleId, details, ct);
            return;
        }

        await Members.Members.GrantAsync(session, PrincipalOf(job), job.RequestedBy, slug, [SystemRoles.AdminRoleId], details, ct);
    }
}
