using barakoCMS.Features.Modules.List;
using barakoCMS.Models;

namespace barakoCMS.Features.Modules.Screens;

/// <summary>
/// Defaults to the largest page, as the module list does, so a console gets every module in one call.
/// </summary>
/// <remarks>
/// The inherited <c>sortOrder</c> is not read. Modules always come back sorted by name, ordinal.
/// </remarks>
internal sealed class ModuleScreensRequest : ListRequest;

/// <summary>
/// One module with the screens the caller may see. Nothing else about the module is here, so the
/// route does not tell a caller who may use none of a module that it exists.
/// </summary>
/// <param name="Name"><see cref="barakoCMS.Modules.IBarakoModule.Name"/>, verbatim.</param>
/// <param name="Glyph">An icon name from the console's icon set, or null.</param>
/// <param name="ConsoleRoutePrefix">
/// The path prefix every route and action of the module's screens sits at or under, or null when the
/// module declares none.
/// </param>
/// <param name="Screens">
/// The same screens <c>GET /api/modules</c> gives this caller for the module: same filter, same
/// order, same renumbering. Never empty.
/// </param>
internal sealed record ModuleScreensEntry(
    string Name,
    string? Glyph,
    string? ConsoleRoutePrefix,
    IReadOnlyList<ModuleScreenSummary> Screens);
