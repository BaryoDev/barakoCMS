using barakoCMS.Features.Queries;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;

namespace barakoCMS.Features.Screens;

/// <summary>The capabilities a screen route asks about for itself.</summary>
internal static class ScreenGates
{
    /// <summary>Who may see every screen with the roles it is for, and not only the ones their own roles are listed on.</summary>
    public static readonly RequiredCapability Manage = new(SystemCapabilities.ManageScreens, ["SuperAdmin", "Admin"]);

    /// <summary>
    /// Who may run a workflow by hand. A workflow action is left out of the screen for a caller without
    /// it, so the console does not draw a button that always answers 403. The run route still checks.
    /// </summary>
    public static readonly RequiredCapability Run = new(SystemCapabilities.RunWorkflows, ["SuperAdmin", "Admin"]);

    /// <summary>
    /// Who may save a dashboard on top of <see cref="Manage"/>. A tile names a saved query, and what a save says
    /// about one (that it exists, what it reads and which fields a role cannot read) is what this capability reads.
    /// </summary>
    public static readonly RequiredCapability Queries = new(SystemCapabilities.ManageQueries, QueryGate.LegacyRoles);
}
