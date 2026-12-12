using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Screens.Create;

/// <summary>
/// POST /api/screens. Stores a list, form or dashboard screen for the caller's tenant.
/// </summary>
/// <remarks>
/// Refused when a role the screen is for cannot read one of its fields, when an action names a
/// transition or workflow that does not exist, and past 100 screens in the tenant. A dashboard also
/// needs <c>manage_queries</c>, and is refused when a tile's saved query is missing or one of its roles
/// cannot run it. The answer is the screen as the manager sees it, with the names of its roles.
/// </remarks>
internal sealed class Endpoint(
    IDocumentSession session,
    ScreenRules rules,
    ScreenReader reader,
    TenantContext tenant) : Endpoint<Request, ScreenResponse>
{
    public override void Configure()
    {
        Post("/api/screens");
        Definition.RequireCapability(SystemCapabilities.ManageScreens, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        if (await ScreenSave.PersonAsync(session, User, ct) is not { } person)
        {
            ThrowError(ScreenSave.PersonOnlyMessage, 403);
            return;
        }

        if (await ScreenSave.LacksQueriesAsync(HttpContext, req.Kind, ct))
        {
            ThrowError(ScreenSave.QueriesMessage, 403);
            return;
        }

        // A dashboard is planned before the lock, so the two cheap refusals come first and spare the plans. They are
        // asked again under the lock, which is the answer that counts. A list or form keeps the order it always had.
        if (req.Kind == ScreenKinds.Dashboard)
        {
            await RefuseTakenAsync(req.Slug, ct);
        }

        var early = await ScreenSave.CheckBeforeLockAsync(rules, req, person, ct);
        await ScreenSave.LockAsync(session, ct);
        await RefuseTakenAsync(req.Slug, ct);

        var check = early ?? await rules.CheckAsync(req, person, ct);
        ValidationFailures.AddRange(ScreenSave.Failures(check));
        ThrowIfAnyErrors();

        var screen = new ScreenDefinition { Id = Guid.NewGuid(), Slug = req.Slug, CreatedAt = DateTime.UtcNow };
        ScreenSave.Fill(screen, req, check, person.Id);
        session.Store(screen);
        await ScreenSave.RecordAsync(session, tenant.Slug, "screen.created", screen, User, ct);
        await session.SaveChangesAsync(ct);

        var shown = (await reader.RenderAsync([screen], ScreenViewer.Admin, ct))[0];
        await Send.OkAsync(shown with { Order = screen.Order }, ct);
    }

    private async Task RefuseTakenAsync(string slug, CancellationToken ct)
    {
        if (await session.Query<ScreenDefinition>().AnyAsync(s => s.Slug == slug, ct))
        {
            ThrowError($"A screen with the slug '{slug}' already exists.", 409);
        }

        if (await session.Query<ScreenDefinition>().CountAsync(ct) >= ScreenLimits.ScreensPerTenant)
        {
            ThrowError($"A tenant holds at most {ScreenLimits.ScreensPerTenant} screens. Delete one first.", 409);
        }
    }
}
