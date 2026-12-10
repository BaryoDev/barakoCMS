using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;

namespace barakoCMS.Features.Screens;

/// <summary>The two capabilities a read of screens asks about for itself.</summary>
internal static class ScreenGates
{
    /// <summary>Who may see every screen with the roles it is for, and not only the ones their own roles are listed on.</summary>
    public static readonly RequiredCapability Manage = new(SystemCapabilities.ManageScreens, ["SuperAdmin", "Admin"]);

    /// <summary>
    /// Who may run a workflow by hand. A workflow action is left out of the screen for a caller without
    /// it, so the console does not draw a button that always answers 403. The run route still checks.
    /// </summary>
    public static readonly RequiredCapability Run = new(SystemCapabilities.RunWorkflows, ["SuperAdmin", "Admin"]);
}
