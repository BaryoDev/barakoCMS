using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;

namespace barakoCMS.Features.Modules.Screens;

/// <summary>
/// GET /api/modules/screens, the module screens the caller may see, for any signed-in caller.
/// </summary>
/// <remarks>
/// <c>GET /api/modules</c> needs <c>view_modules</c>, so a role that may use a module's screens and
/// may not list modules had no way to learn they exist. This route answers that, and the gate on the
/// list does not change. Which screens a caller sees is decided by <see cref="ModuleScreenAccess"/>,
/// the same class the list asks.
///
/// A module with no visible screen, a disabled module and a module with no screens are absent.
/// Stored screens are not here, they have their own route, <c>GET /api/screens</c>.
///
/// No capability and no role. An API key is refused by <see cref="barakoCMS.Infrastructure.Auth.ApiKeyScopeProcessor"/>,
/// as on every route outside the content API, because the route carries no capability a key scope
/// could grant. The answer differs by caller and a grant can be taken away, so every response on the
/// route is sent <c>Cache-Control: no-store</c>, whatever the status, through
/// <see cref="barakoCMS.Infrastructure.Security.SecurityHeaders.IsNoStorePath"/>.
/// </remarks>
internal sealed class Endpoint(ModuleCatalogue catalogue, ModuleScreenAccess access)
    : Endpoint<ModuleScreensRequest, PaginatedResponse<ModuleScreensEntry>>
{
    public override void Configure()
    {
        Get("/api/modules/screens"); // authenticated by default
        Description(b => b
            .Produces<PaginatedResponse<ModuleScreensEntry>>(200)
            .Produces(401)
            .Produces(403));
    }

    public override async Task HandleAsync(ModuleScreensRequest req, CancellationToken ct)
    {
        var entries = new List<ModuleScreensEntry>();
        foreach (var entry in catalogue.Entries)
        {
            var screens = await access.VisibleAsync(User, entry, ct);
            if (screens.Count > 0)
            {
                entries.Add(new ModuleScreensEntry(entry.Name, entry.Glyph, entry.ConsoleRoutePrefix, screens));
            }
        }

        IReadOnlyList<ModuleScreensEntry> modules = entries
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();

        await Send.OkAsync(modules.ToPagedResponse(req), ct);
    }
}
