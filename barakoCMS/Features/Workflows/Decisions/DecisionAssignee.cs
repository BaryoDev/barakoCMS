using System.Security.Claims;
using barakoCMS.Features.Roles;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Decisions;

/// <summary>
/// Who may answer a Decision, as the step stored it on the wait, and who is asking.
/// </summary>
/// <remarks>
/// The assignee is written on the wait when the step parks, already resolved, so the answer route
/// never reads who may answer from the task entry, which anyone with update on its type can edit.
/// It is <c>user:</c> and a user id, or <c>role:</c> and a role id, found by name when the step began, so
/// renaming a role afterwards changes nothing and a second role given the old name is not the assignee.
/// It is never served.
/// </remarks>
internal static class DecisionAssignee
{
    public static string ForUser(Guid id) => "user:" + id.ToString("N");

    public static string ForRole(Guid id) => "role:" + id.ToString("N");

    /// <summary>
    /// The person behind a request, or null: an API key, a station, a service principal, a token with
    /// no user, a user who no longer exists, one who is blocked and one with no access to this tenant
    /// are not people who may answer.
    /// </summary>
    public static async Task<User?> CallerAsync(
        IDocumentSession session, ClaimsPrincipal principal, TenancyOptions? tenancy, CancellationToken ct)
    {
        if (principal.HasClaim("auth_method", "apikey") || principal.HasClaim("auth_method", "station")
            || ActingCaller.PrincipalIdOf(principal) is not null
            || !Guid.TryParse(principal.FindFirst("UserId")?.Value, out var id))
        {
            return null;
        }

        var user = await session.LoadAsync<User>(id, ct);
        if (user is null || AccountBlock.Is(user)) return null;

        return await ScheduledRunIdentity.TenantDenialAsync(session, user, tenancy, ct) is null ? user : null;
    }

    /// <summary>The ids of the roles the user holds in this tenant now, read from the stored user and membership.</summary>
    public static async Task<HashSet<Guid>> HeldRoleIdsAsync(IQuerySession session, User user, CancellationToken ct)
    {
        var slug = TenantScopes.SlugFor(session.TenantId);
        var ids = await MembershipRoles.EffectiveRoleIdsAsync(session, user, slug, ct);
        if (ids.Count == 0) return [];

        var roles = await session.Query<Role>().Where(r => r.DeletedAt == null && ids.Contains(r.Id)).ToListAsync(ct);
        return roles.Where(r => RoleScope.Reaches(r, slug)).Select(r => r.Id).ToHashSet();
    }

    /// <summary>Whether the stored assignee is this user, or a role they hold.</summary>
    public static bool Matches(string? assignee, User user, IReadOnlySet<Guid> heldRoles) =>
        assignee is { Length: > 0 }
        && (assignee.StartsWith("user:", StringComparison.Ordinal)
            ? string.Equals(assignee, ForUser(user.Id), StringComparison.Ordinal)
            : assignee.StartsWith("role:", StringComparison.Ordinal)
              && Guid.TryParseExact(assignee["role:".Length..], "N", out var role)
              && heldRoles.Contains(role));

    public static bool IsRole(string? assignee) => assignee?.StartsWith("role:", StringComparison.Ordinal) == true;

    /// <summary>The roles this tenant reaches under that name. More than one means the name does not say who may answer.</summary>
    public static async Task<List<Role>> ReachableRolesAsync(IQuerySession session, string name, CancellationToken ct)
    {
        var slug = TenantScopes.SlugFor(session.TenantId);
        var named = await session.Query<Role>().Where(r => r.DeletedAt == null && r.Name == name).ToListAsync(ct);
        return [.. named.Where(r => RoleScope.Reaches(r, slug))];
    }
}
