using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Screens.Update;

/// <summary>
/// PUT /api/screens/{slug}. Replaces a stored screen. Takes the same checks as the create, and
/// leaves the slug and the creation time alone.
/// </summary>
internal sealed class Endpoint(
    IDocumentSession session,
    ScreenRules rules,
    ScreenReader reader,
    TenantContext tenant) : Endpoint<Request, ScreenResponse>
{
    public override void Configure()
    {
        Put("/api/screens/{slug}");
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

        // A dashboard is planned before the lock, so a screen that is not there is answered first and spares the plans.
        // The read under the lock below is the answer that counts. A list or form keeps the order it always had.
        if (req.Kind == ScreenKinds.Dashboard && !await session.Query<ScreenDefinition>().AnyAsync(s => s.Slug == req.Slug, ct))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var early = await ScreenSave.CheckBeforeLockAsync(rules, req, person, ct);
        await ScreenSave.LockAsync(session, ct);

        var screen = await session.Query<ScreenDefinition>().FirstOrDefaultAsync(s => s.Slug == req.Slug, ct);
        if (screen is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var check = early ?? await rules.CheckAsync(req, person, ct);
        ValidationFailures.AddRange(ScreenSave.Failures(check));
        ThrowIfAnyErrors();

        ScreenSave.Fill(screen, req, check, person.Id);
        session.Store(screen);
        await ScreenSave.RecordAsync(session, tenant.Slug, "screen.updated", screen, User, ct);
        await session.SaveChangesAsync(ct);

        var shown = (await reader.RenderAsync([screen], ScreenViewer.Admin, ct))[0];
        await Send.OkAsync(shown with { Order = screen.Order }, ct);
    }
}
