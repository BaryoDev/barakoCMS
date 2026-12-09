using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Tenants.Erase;

/// <summary>
/// POST /api/tenants/{handle}/erase: removes a tenant and every row that carries its id or slug
/// (platform admin).
/// </summary>
/// <remarks>
/// <para>
/// The tenant has to be switched off first (Suspended or Archived), and the body repeats its handle in
/// <c>confirm</c>. The default tenant is refused. Nothing is removed while the list of where a tenant's
/// data lives names a table it cannot speak for (an undeclared document, a module switched off or a
/// library skipped, a store that is not counted and not handled): the answer is 409 and names each one.
/// </para>
/// <para>
/// It removes rows in batches, under a lock for the tenant, and stops after
/// <c>Tenants:Erase:MaxRowsPerCall</c> rows with 202 and the tables left. Calling again carries on from
/// what is left, and so does a call after a crash. The tenant's own row is the one row kept: it becomes a
/// tombstone (status Erased, the slug and the counts), so the slug stays refused. The platform's audit gets a
/// <c>tenant.erased</c> row that holds counts per table and no entry data. People whose only membership was the
/// tenant keep their user row, and the response counts them in <c>peopleKept</c>.
/// </para>
/// </remarks>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class Endpoint(
    IQuerySession session,
    IConfiguration configuration,
    TenantEraser eraser) : Endpoint<Request, Response>
{
    public override void Configure()
    {
        Post("/api/tenants/{handle}/erase");
        Definition.RequireCapability(SystemCapabilities.ManageTenants, "SuperAdmin");
        Claims("UserId");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        // A tenant-scoped SuperAdmin (a membership role) reaches every tenant's data through this route
        // if only the gate is asked, so the capability has to come from the caller's own global roles.
        if (!await PlatformScope.HoldsGloballyAsync(
                session, User, configuration, SystemCapabilities.ManageTenants, ["SuperAdmin"], ct))
        {
            ThrowError(PlatformScope.DeploymentWideMessage, 403);
        }

        var handle = req.Handle.Trim().ToLowerInvariant();
        if (handle == Tenant.DefaultSlug)
        {
            ThrowError("The default tenant cannot be erased.", 400);
        }

        if (!TenantHandles.IsValidHandle(handle))
        {
            ThrowError("handle is not a valid tenant handle.", 400);
        }

        Guid.TryParse(User.FindFirst("UserId")?.Value, out var actorId);
        var outcome = await eraser.EraseAsync(
            handle, actorId, User.FindFirst("Username")?.Value, TenantEraseLimits.From(configuration), ct);

        switch (outcome.Kind)
        {
            case TenantEraseKind.NotFound:
                await Send.NotFoundAsync(ct);
                return;
            case TenantEraseKind.Refused:
                ThrowError(outcome.Message!, 409);
                return;
            default:
                await Send.ResponseAsync(ResponseFor(handle, outcome), outcome.Kind == TenantEraseKind.Erased ? 200 : 202, ct);
                return;
        }
    }

    private static Response ResponseFor(string handle, TenantEraseOutcome outcome) => new()
    {
        Handle = handle,
        Complete = outcome.Kind == TenantEraseKind.Erased,
        Deleted = new Dictionary<string, long>(outcome.Deleted),
        Total = outcome.Deleted.Values.Sum(),
        Remaining = [.. outcome.Names],
        FailedFiles = [.. outcome.FailedFiles],
        PeopleKept = outcome.PeopleKept,
        Warnings = [.. outcome.Warnings],
    };
}
