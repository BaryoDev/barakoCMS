using System.Security.Claims;

namespace barakoCMS.Infrastructure.Retention;

/// <summary>Who an audit row names when the retention sweep, and not a person, erased something.</summary>
internal static class RetentionActor
{
    public const string Name = "retention";

    /// <summary>The reason recorded on an erase the sweep made, next to the route's own audit fields.</summary>
    public const string Reason = "retention window";

    /// <summary>A caller with no user id and the username <see cref="Name"/>, for the erase helpers that take a principal.</summary>
    public static ClaimsPrincipal Principal { get; } =
        new(new ClaimsIdentity([new Claim("Username", Name)], authenticationType: Name));
}
