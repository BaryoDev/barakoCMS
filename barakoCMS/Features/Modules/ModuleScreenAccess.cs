using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Modules.List;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace barakoCMS.Features.Modules;

/// <summary>
/// Which screens of a module a caller may see. The one place the rule lives: <c>GET /api/modules</c>
/// and <c>GET /api/modules/screens</c> both ask it, so the two never disagree.
/// </summary>
/// <remarks>
/// Scoped, so the answers it remembers last for one request. The answer for a capability is asked
/// once, since several modules may name the same one. The memory is dropped if it is ever asked for a
/// different caller, so a held answer is never read for someone else.
/// </remarks>
internal sealed class ModuleScreenAccess(ICallerCapabilities capabilities, IQuerySession session, IConfiguration configuration)
{
    private readonly Dictionary<string, bool> held = new(StringComparer.Ordinal);
    private ClaimsPrincipal? heldFor;

    /// <summary>
    /// The screens of an enabled module whose capability the caller holds. Sorted by the declared
    /// order, then renumbered 0 to n-1 among what the caller sees, so a gap in the numbers does not
    /// show that a screen was left out.
    /// </summary>
    public async Task<IReadOnlyList<ModuleScreenSummary>> VisibleAsync(
        ClaimsPrincipal caller, ModuleCatalogueEntry entry, CancellationToken ct)
    {
        if (!ReferenceEquals(heldFor, caller))
        {
            held.Clear();
            heldFor = caller;
        }

        if (!entry.Enabled)
        {
            return [];
        }

        var visible = new List<ModuleScreen>();
        foreach (var screen in entry.Screens.Select((s, i) => (s, i)).OrderBy(x => x.s.Order).ThenBy(x => x.i).Select(x => x.s))
        {
            var allowed = await HoldsAsync(caller, screen.Capability, deploymentWide: false, ct)
                && (!screen.DeploymentWide || await HoldsAsync(caller, screen.Capability, deploymentWide: true, ct));

            if (allowed)
            {
                visible.Add(screen);
            }
        }

        // A link is answered only when its target is among the screens this caller sees.
        var slugs = visible.Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
        return visible.Select((s, i) => ModuleScreenSummary.From(s, i, slugs)).ToList();
    }

    /// <summary>
    /// Whether the caller holds the capability, in the current tenant or, for a deployment-wide
    /// screen, through a global role: the check such a module's routes make with the same
    /// legacy role names as the seeded Admin role. Asked once per capability and kind of check.
    /// </summary>
    private async Task<bool> HoldsAsync(ClaimsPrincipal caller, string capability, bool deploymentWide, CancellationToken ct)
    {
        var heldKey = deploymentWide ? "global:" + capability : capability;
        if (!held.TryGetValue(heldKey, out var answer))
        {
            answer = deploymentWide
                ? await PlatformScope.HoldsGloballyAsync(session, caller, configuration, capability, SystemRoles.LegacyNames(SystemRoles.Admin), ct)
                : await capabilities.HoldsAsync(caller, capability, ct);
            held[heldKey] = answer;
        }

        return answer;
    }
}
