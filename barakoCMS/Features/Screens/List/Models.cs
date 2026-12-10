using barakoCMS.Models;
using FastEndpoints;

namespace barakoCMS.Features.Screens.List;

/// <summary>The page defaults to the largest, so a console gets the screens in one call.</summary>
internal sealed class Request : ListRequest
{
    /// <summary>
    /// Every screen in the tenant with the names of its roles, as stored. Needs <c>manage_screens</c>,
    /// and answers 403 without it.
    /// </summary>
    [QueryParam]
    public bool All { get; set; }
}
