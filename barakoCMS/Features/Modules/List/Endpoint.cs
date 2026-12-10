using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Modules.List;

/// <summary>
/// GET /api/modules, reporting every module this instance saw, whether it runs, and what the
/// schema preflight found for it.
/// </summary>
/// <remarks>
/// Read from the <see cref="ModuleCatalogue"/> <c>AddBarakoCMS</c> built, which holds what the host
/// added or discovery found, not a list somebody maintains alongside it. The catalogue rather than
/// the <see cref="IBarakoModule"/> singletons, because those hold only the modules the enabled list
/// let run, and a module switched off by configuration is still installed.
///
/// Gated on <c>Roles("SuperAdmin", "Admin")</c> rather than on a capability. Every name in
/// <see cref="SystemCapabilities"/> covers a management surface this endpoint neither reads nor
/// writes. See issue #185 for the whole argument, and
/// <c>RoleGateTests.The_core_routes_still_on_a_role_name_are_the_two_that_are_meant_to_be</c> for the
/// pinned list this belongs to now that #443 has migrated everything else.
/// </remarks>
internal sealed class Endpoint(
    ModuleCatalogue catalogue,
    ModuleSchemaReport schema,
    ICallerCapabilities capabilities,
    IQuerySession session,
    IConfiguration configuration) : Endpoint<ListModulesRequest, PaginatedResponse<ModuleSummary>>
{
    public override void Configure()
    {
        Get("/api/modules");
        Definition.RequireCapability(SystemCapabilities.ViewModules, "SuperAdmin", "Admin");
    }

    public override async Task HandleAsync(ListModulesRequest req, CancellationToken ct)
    {
        // Ordered by name so two calls, and two deployments of the same set, agree. Registration
        // order is meaningful to the host (it decides who configures first) and meaningless here.
        var held = new Dictionary<string, bool>(StringComparer.Ordinal);
        var summaries = new List<ModuleSummary>();
        foreach (var entry in catalogue.Entries)
        {
            summaries.Add(Summarise(entry, await VisibleScreensAsync(entry, held, ct)));
        }

        IReadOnlyList<ModuleSummary> modules = summaries
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();

        await Send.OkAsync(modules.ToPagedResponse(req), ct);
    }

    /// <summary>
    /// Unknown, not ready, whenever the preflight has nothing on the module: the check was switched
    /// off, or the module is not enabled and so registered no schema for it to look at. The route
    /// prefix goes only with screens the caller sees, so it is not shown to one who sees none.
    /// </summary>
    private ModuleSummary Summarise(ModuleCatalogueEntry entry, IReadOnlyList<ModuleScreenSummary> screens)
    {
        var finding = entry.Enabled ? schema.For(entry.Name) : null;
        return new ModuleSummary(
            entry.Name,
            entry.ContractVersion,
            entry.Enabled,
            finding?.State ?? ModuleSchemaState.Unknown,
            finding?.Changes.Select(c => c.Name).ToArray() ?? [],
            entry.PackageId,
            entry.PackageVersion,
            entry.Category,
            entry.Description,
            entry.Glyph,
            entry.Enabled ? entry.Cards.Select(c => new ModuleCardSummary(c.Id, c.Title, c.Route, c.RefreshLabel)).ToArray() : [],
            screens,
            screens.Count > 0 ? entry.ConsoleRoutePrefix : null);
    }

    /// <summary>
    /// The screens of an enabled module whose capability the caller holds. The answer for a name is
    /// asked once per request, since several modules may name the same capability. Sorted by the
    /// declared order, then renumbered 0 to n-1 among what the caller sees, so a gap in the numbers
    /// does not show that a screen was left out.
    /// </summary>
    private async Task<IReadOnlyList<ModuleScreenSummary>> VisibleScreensAsync(
        ModuleCatalogueEntry entry, Dictionary<string, bool> held, CancellationToken ct)
    {
        var visible = new List<ModuleScreenSummary>();
        if (!entry.Enabled)
        {
            return visible;
        }

        foreach (var screen in entry.Screens.Select((s, i) => (s, i)).OrderBy(x => x.s.Order).ThenBy(x => x.i).Select(x => x.s))
        {
            var allowed = await HoldsAsync(held, screen.Capability, deploymentWide: false, ct)
                && (!screen.DeploymentWide || await HoldsAsync(held, screen.Capability, deploymentWide: true, ct));

            if (allowed)
            {
                visible.Add(ModuleScreenSummary.From(screen, visible.Count));
            }
        }

        return visible;
    }

    /// <summary>
    /// Whether the caller holds the capability, in the current tenant or, for a deployment-wide
    /// screen, through a global role: the check such a module's routes make with the same
    /// legacy role names as the seeded Admin role. Asked once per capability and kind of check.
    /// </summary>
    private async Task<bool> HoldsAsync(Dictionary<string, bool> held, string capability, bool deploymentWide, CancellationToken ct)
    {
        var key = deploymentWide ? "global:" + capability : capability;
        if (!held.TryGetValue(key, out var answer))
        {
            answer = deploymentWide
                ? await PlatformScope.HoldsGloballyAsync(session, User, configuration, capability, SystemRoles.LegacyNames(SystemRoles.Admin), ct)
                : await capabilities.HoldsAsync(User, capability, ct);
            held[key] = answer;
        }

        return answer;
    }
}
