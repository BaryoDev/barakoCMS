using barakoCMS.Features.Tenants.Exports;
using barakoCMS.Features.Tenants.TenantDocuments;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.Imports.Check;

/// <summary>
/// POST /api/tenants/{handle}/imports/check: reads a tenant export archive from the import folder and answers what an
/// import of it into the handle would write and skip, without writing any of it (platform admin).
/// </summary>
/// <remarks>
/// <para>
/// Read only. The archive is opened with <c>FileShare.Read</c>, nothing is extracted, and only the manifest is read: the
/// entry count from the end of the zip, then every entry name, then the manifest. This host's own tables decide what
/// is imported, so a name, a mode or a type in the file is compared and never resolved. The plan is advice: an import
/// repeats every check under the handle's erase lock.
/// </para>
/// <para>
/// 409 when <c>Tenants:Import:Directory</c> is not set, 404 for a file that is not there, 400 for a name that is not
/// a bare .zip name, a file that is a link, and the default tenant or a handle that is not valid, 403 for a caller
/// without <c>manage_tenants</c> from their own global roles. An archive that cannot be read, or that this host
/// refuses, is a 200 whose <c>refusals</c> say so in fixed sentences. One audit row, <c>tenant.import.checked</c>, is
/// written to the platform's audit with the handle, the file name, the counts and the caller.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(
    IQuerySession session,
    IDocumentStore store,
    IConfiguration configuration,
    TenantDocumentWalker walker,
    ILogger<Endpoint> logger) : Endpoint<Request, Response>
{
    public const string CheckedAction = "tenant.import.checked";

    public override void Configure()
    {
        Post("/api/tenants/{handle}/imports/check");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var access = await TenantImportAccess.CheckAsync(session, User, configuration, req.Handle, ct);
        if (!access.Allowed)
        {
            ThrowError(access.Message!, access.Status);
            return;
        }

        var options = TenantImportOptions.From(configuration);
        if (!options.Configured)
        {
            ThrowError("Tenant import is not configured. Set Tenants:Import:Directory.", 409);
            return;
        }

        var path = options.PathOf(req.File);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            ThrowError("file must be a regular file in the import folder, not a link.", 400);
            return;
        }

        var response = await PlanAsync(path, access.Handle, ct);
        await RecordAsync(access, req.File, response, ct);
        logger.LogInformation(
            "Tenant import check of {Handle} from {File}: {Refusals} refusals, can import {CanImport}.",
            access.Handle, req.File, response.Refusals.Count, response.CanImport);
        await Send.OkAsync(response, ct);
    }

    private async Task<Response> PlanAsync(string path, string handle, CancellationToken ct)
    {
        var limits = TenantExportOptions.From(configuration);
        var state = await TenantImportAccess.StateOfAsync(session, handle, ct);
        var version = barakoCMS.Features.Monitoring.Meta.Endpoint.ReadVersion();
        TenantImportArchiveRead read;
        try
        {
            // An empty file is no zip, and a named pipe reports no length: neither is opened, since opening a pipe waits for a writer.
            if (new FileInfo(path).Length == 0)
            {
                return TenantImportPlanner.Unreadable([TenantImportArchive.NotAZip], state, version);
            }

            // The read is synchronous and can take seconds for a large archive, so it does not hold the request's thread.
            read = await Task.Run(() =>
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.None);
                return TenantImportArchive.Read(file, limits.PartMaxBytes, ct);
            }, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return TenantImportPlanner.Unreadable([TenantImportArchive.Unreadable], state, version);
        }

        using (read.Manifest)
        {
            if (!read.Readable)
            {
                return TenantImportPlanner.Unreadable(read.Refusals, state, version);
            }

            var manifest = TenantImportManifest.Parse(read.Manifest!.RootElement);
            var host = new TenantImportHost(handle, version, state, walker.Inventory(), limits.MaxBytes);
            return TenantImportPlanner.Build(manifest, read.Entries, host);
        }
    }

    private async Task RecordAsync(TenantImportAccess.Result access, string file, Response plan, CancellationToken ct)
    {
        var metadata = new Dictionary<string, object>
        {
            ["file"] = file,
            ["canImport"] = plan.CanImport,
            ["handleState"] = plan.Handle.State,
            ["willImportSources"] = plan.WillImport.Count,
            ["willImportRows"] = plan.WillImport.Sum(s => s.Rows),
            ["willSkipSources"] = plan.WillSkip.Count,
            ["willSkipRows"] = plan.WillSkip.Sum(s => s.Rows),
            ["unknownSources"] = plan.UnknownSources.Count,
            ["refusals"] = plan.Refusals.Count,
        };
        await using var write = store.LightweightSession();
        await AuditLog.RecordAsync(
            write, Tenant.DefaultSlug, CheckedAction, access.ActorId == Guid.Empty ? null : access.ActorId, access.ActorName,
            "TenantImport", access.Handle, metadata, null, ct);
        await write.SaveChangesAsync(ct);
    }
}
