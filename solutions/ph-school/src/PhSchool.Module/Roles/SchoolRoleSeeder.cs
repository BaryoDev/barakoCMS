using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;

namespace PhSchool.Module.Roles;

/// <summary>
/// Stores the school roles with their permission rules. A rule an operator changed since is kept:
/// a content type the role has no rule for is added, a new status step and a new field too, and a rule of an earlier version
/// that nobody changed is taken away when this one withdrew it.
/// </summary>
/// <remarks>
/// Written here and not through <c>ContentPermissionDefaults</c>, which carries no conditions: a
/// teacher is held to their own classes.
/// </remarks>
internal static class SchoolRoleSeeder
{
    public static async Task SeedAsync(IDocumentSession session, CancellationToken ct)
    {
        var types = SchoolTypeDefinitions.All().ToDictionary(t => t.Name);
        var offered = await session.LoadAsync<OfferedFields>(OfferedFields.TheOne, ct) ?? new OfferedFields();
        foreach (var defaults in SchoolRoleRules.All)
        {
            var stored = await session.LoadAsync<Role>(defaults.Role.Id, ct);
            var role = stored is { DeletedAt: null } ? stored : NewRole(defaults);
            role.SystemCapabilities = [.. role.SystemCapabilities.Union(defaults.Capabilities, StringComparer.OrdinalIgnoreCase)];
            // Whatever fields it listed: those are the ones its own version had.
            role.Permissions.RemoveAll(p =>
                p is { Read: { Enabled: true, Conditions: null or { Count: 0 } }, Create.Enabled: false, Update.Enabled: false, Delete.Enabled: false }
                && SchoolRoleRules.OpenReadWithdrawn.Contains((role.Id, p.ContentTypeSlug)));

            foreach (var access in defaults.Access)
            {
                var held = role.Permissions.Find(p => p.ContentTypeSlug == access.ContentType);
                AddSteps(held, access, types[access.ContentType]);
                Offer(held, types[access.ContentType], defaults.Role, offered);
            }

            foreach (var access in defaults.Access.Where(a => role.Permissions.All(p => p.ContentTypeSlug != a.ContentType)))
            {
                role.Permissions.Add(ToPermission(access, types[access.ContentType], defaults.Role));
            }

            session.Store(role);
        }

        session.Store(offered);
    }

    /// <summary>
    /// Gives a role that reads a list of fields the ones that are new since it was given that list. What it was offered
    /// before and does not have was taken away by the school, and stays away.
    /// </summary>
    private static void Offer(ContentTypePermission? held, ContentTypeDefinition type, SeededRole role, OfferedFields offered)
    {
        var shown = ShownTo(type, role) ?? [.. type.Fields.Select(f => f.Name)];
        var key = OfferedFields.KeyOf(role.Id, type.Name);
        if (held?.Read.ReadableFields is { } readable)
        {
            var before = offered.Fields.GetValueOrDefault(key);
            readable.AddRange(shown.Where(f => before is null ? OfferedFields.NewWhenFirstKept.Contains((type.Name, f)) : !before.Contains(f)).Except(readable).ToList());
        }

        offered.Fields[key] = shown;
    }

    private static Role NewRole(RoleDefaults defaults) => new()
    {
        Id = defaults.Role.Id,
        Name = defaults.Role.Name,
        Description = defaults.Description,
        IsPlatform = true,
    };

    private static ContentTypePermission ToPermission(TypeAccess access, ContentTypeDefinition type, SeededRole role)
    {
        PermissionRule Rule(bool enabled, bool owned) => new()
        {
            Enabled = enabled,
            Conditions = enabled && owned && access.OwnerPath is { } path ? OwnedBy(path) : null,
        };

        var permission = new ContentTypePermission
        {
            ContentTypeSlug = access.ContentType,
            // Core follows no reference on a create, so the hooks hold a teacher to their class there.
            Create = Rule(access.Create, owned: false),
            Read = Rule(access.Read, owned: true),
            Update = Rule(access.Update, owned: true),
        };
        permission.Read.ReadableFields = ShownTo(type, role);
        AddSteps(permission, access, type);
        return permission;
    }

    private static void AddSteps(ContentTypePermission? permission, TypeAccess access, ContentTypeDefinition type)
    {
        foreach (var step in (type.Lifecycle?.Transitions ?? []).Where(t => access.Update || access.Steps.Contains(t.Name)))
        {
            permission?.Transitions.TryAdd(step.Name, new PermissionRule { Enabled = true });
        }
    }

    private static Dictionary<string, object> OwnedBy(string path) =>
        new() { [path] = new Dictionary<string, object> { ["_eq"] = "$CURRENT_USER" } };

    /// <summary>
    /// The fields the role sees, or null when that is all of them. Masking alone is not enough: the
    /// entries search matches masked values, so a caller could test a guess at one. A caller with a
    /// field set searches only the fields in it.
    /// </summary>
    private static List<string>? ShownTo(ContentTypeDefinition type, SeededRole role)
    {
        var id = role.Id.ToString();
        var shown = type.Fields
            .Where(f => f.Sensitivity == SensitivityLevel.Public || f.VisibleToRoles.Contains(id))
            .Select(f => f.Name)
            .ToList();
        return shown.Count == type.Fields.Count ? null : shown;
    }
}
