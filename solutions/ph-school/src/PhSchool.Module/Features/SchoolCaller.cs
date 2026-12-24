using System.Security.Claims;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;

namespace PhSchool.Module.Features;

/// <summary>What the caller of an endpoint may do, asked of the same rules the generic entry routes ask.</summary>
internal sealed class SchoolCaller(IQuerySession session, IPermissionResolver permissions)
{
    /// <summary>The entry, or null when there is none of that type here or the caller's read rules do not grant it.</summary>
    public async Task<Content?> FindReadableAsync(ClaimsPrincipal caller, string type, Guid id, CancellationToken ct)
    {
        var entry = await session.LoadAsync<Content>(id, ct);
        return entry?.ContentType == type && await MayAsync(caller, "read", entry, ct) ? entry : null;
    }

    public Task<bool> HoldsAsync(Guid userId, string capability, CancellationToken ct) => permissions.HasCapabilityAsync(userId, capability, ct);

    public async Task<bool> MayAsync(ClaimsPrincipal caller, string action, Content entry, CancellationToken ct) =>
        caller.TryGetUserId(out var userId)
        && await session.LoadAsync<User>(userId, ct) is { } user
        && await permissions.CanPerformActionAsync(user, entry.ContentType, action, entry, ct);

    /// <summary>
    /// The fields the caller may read of the entries of a type that point at a class or a section, or null when
    /// they may read none of those entries. It is asked once for all of them, since the rules of a role go by where an entry points.
    /// </summary>
    public async Task<FieldSet?> FieldsOfAsync(ClaimsPrincipal caller, string type, string field, Guid id, CancellationToken ct)
    {
        var any = new Content { Id = Guid.NewGuid(), ContentType = type, Data = new() { [field] = id.ToString() } };
        return caller.TryGetUserId(out var userId)
            && await session.LoadAsync<User>(userId, ct) is { } user
            && await permissions.CanPerformActionAsync(user, type, "read", any, ct)
                ? await permissions.FieldSetAsync(user, type, "read", any, ct)
                : null;
    }
}
