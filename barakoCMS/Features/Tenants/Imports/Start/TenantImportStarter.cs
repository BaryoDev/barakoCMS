using System.Security.Cryptography;
using System.Text;
using barakoCMS.Features.Tenants.Erase;
using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Services;
using Marten;
using PlanResponse = barakoCMS.Features.Tenants.Imports.Check.Response;

namespace barakoCMS.Features.Tenants.Imports.Start;

internal enum TenantImportStartKind
{
    /// <summary>The handle is claimed and the job is queued. A 202.</summary>
    Started,

    /// <summary>The archive is not in the import folder. A 404.</summary>
    NoFile,

    /// <summary>The file is a link. A 400.</summary>
    BadFile,

    /// <summary>Nothing was claimed, and the message says why. A 409.</summary>
    Refused,

    /// <summary>The archive or the handle is not one this host would import, and the plan says why. A 409.</summary>
    Plan,
}

internal sealed record TenantImportStartResult(TenantImportStartKind Kind, string? Message, PlanResponse? Plan, TenantImportJob? Job)
{
    public static TenantImportStartResult Refuse(string message) => new(TenantImportStartKind.Refused, message, null, null);
}

/// <summary>
/// The steps of a start, in the order that keeps two starts, an erase and a create of one handle from claiming it together:
/// the gate, the file, the deployment's start lock (held to the commit), the handle's erase lock (held to the commit), whether
/// this deployment could erase the handle later, the plan, then the claim, the job, the queued run and the audit row in one
/// save. Nothing is claimed before every step has passed.
/// </summary>
internal sealed class TenantImportStarter(
    IDocumentStore store,
    IConfiguration configuration,
    TenantDocumentWalker walker,
    TenantEraser eraser,
    TenantImportService service,
    ITenantImportWriter writer,
    TenantImportFileHost fileHost)
{
    /// <summary>The advisory lock a start holds from before it counts the running imports until its claim has committed.</summary>
    internal static readonly long StartLockKey =
        BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes("barakocms:tenant-import:start")));

    public async Task<TenantImportStartResult> StartAsync(
        TenantImportAccess.Result access, string file, bool enableWorkflows, CancellationToken ct, bool importMembers = false)
    {
        var options = TenantImportOptions.From(configuration);
        if (!options.Configured)
        {
            return TenantImportStartResult.Refuse(TenantImportMessages.RouteNotConfigured);
        }

        // The gate: a host whose writer cannot write a whole import claims nothing that no run could fill. The writer a host registers can.
        if (!writer.Available)
        {
            return TenantImportStartResult.Refuse(TenantImportMessages.NotAvailable);
        }

        var found = TenantImportFile.Inspect(options, file);
        if (!found.Usable)
        {
            return found.Status == 404
                ? new(TenantImportStartKind.NoFile, null, null, null)
                : new(TenantImportStartKind.BadFile, found.Message, null, null);
        }

        // Held until the claim has committed, so two starts for two handles cannot both count no running import.
        await using var start = await AdvisoryLease.AcquireAsync(store, StartLockKey, ct);
        if (start is null)
        {
            return TenantImportStartResult.Refuse(TenantImportMessages.StartBusy);
        }

        if (start.PoolerSuspected)
        {
            return TenantImportStartResult.Refuse(AdvisoryLease.PoolerMessage(StartLockKey));
        }

        if (await TenantImportJobs.ActiveAnywhereAsync(store, configuration, ct) is var (busyHandle, busyId))
        {
            return TenantImportStartResult.Refuse(TenantImportMessages.AlreadyRunning(busyHandle, busyId));
        }

        await using var guard = await TenantWriteGuard.TakeForNewAsync(store, access.Handle, ct);
        if (guard.Refusal is { } held)
        {
            return TenantImportStartResult.Refuse(held.Message!);
        }

        return await ClaimAsync(access, file, found.Path, enableWorkflows, importMembers, ct);
    }

    /// <summary>The steps under both locks: the deployment's erase capability, the plan, and the claim.</summary>
    private async Task<TenantImportStartResult> ClaimAsync(
        TenantImportAccess.Result access, string file, string path, bool enableWorkflows, bool importMembers, CancellationToken ct)
    {
        // A failed import is recovered by an erase, so a deployment that could not erase the handle does not start one.
        if (eraser.DeploymentRefusal(access.Handle) is { } cannotErase)
        {
            return TenantImportStartResult.Refuse(TenantImportMessages.CannotEraseLead + cannotErase.Message!);
        }

        await using var registry = store.QuerySession();
        var state = await TenantImportAccess.StateOfAsync(registry, access.Handle, ct);
        var planned = await TenantImportPlans.PlanAsync(path, access.Handle, state, TenantExportOptions.From(configuration), walker, ct, importMembers, fileHost.CanImport(access.Handle));
        if (!planned.Accepted)
        {
            return new(TenantImportStartKind.Plan, null, planned.Plan, null);
        }

        var created = await service.CreateAsync(access.Handle, file, enableWorkflows, planned, access.ActorId, access.ActorName, ct, importMembers);
        return created.Kind switch
        {
            TenantImportCreateKind.Created => new(TenantImportStartKind.Started, null, null, created.Job),
            TenantImportCreateKind.BeingErased => TenantImportStartResult.Refuse(TenantImportMessages.HandleBeingErased),
            _ => TenantImportStartResult.Refuse(TenantImportMessages.HandleTaken),
        };
    }
}
