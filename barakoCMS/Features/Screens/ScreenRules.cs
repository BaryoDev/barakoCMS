using System.Security.Claims;
using barakoCMS.Core;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Roles;
using barakoCMS.Features.Workflows;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>What a save found out: the problems, or the screen's parts as they are stored.</summary>
internal sealed class ScreenChecked
{
    public List<(string Property, string Message)> Errors { get; } = [];

    /// <summary>The content type under the name it is defined with.</summary>
    public string ContentType { get; set; } = string.Empty;

    public List<ScreenField> Fields { get; } = [];

    public List<ScreenAction> Actions { get; } = [];

    /// <summary>The ids of the roles, once each, in the order they were given.</summary>
    public List<string> RoleIds { get; } = [];

    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// The checks a save makes against the database, in one pass: the content type and its fields, the
/// roles, whether each role may read each field, and that every action names a transition or a
/// workflow that exists. Reports at most <see cref="ScreenLimits.ErrorsReported"/> problems.
/// </summary>
/// <remarks>
/// A role's reading is judged the way a role preview judges a draft: a resolver and a sensitivity
/// service made for this request, pinned to the one role, then asked about the field with no entry.
/// That covers the field's level, <c>VisibleToRoles</c>, the Read rule's readable fields and owner
/// hidden fields. A role with no enabled Read rule on the type reads nothing, so it is refused too.
/// A row condition depends on the entry and is not judged. This is the screen's check only: a read
/// of the rows goes through the content routes, which judge the caller.
/// </remarks>
internal sealed class ScreenRules(
    IDocumentSession session,
    IConditionEvaluator conditions,
    IConfiguration configuration,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant,
    IEventEnvelopeContext envelope,
    ILoggerFactory loggers)
{
    public async Task<ScreenChecked> CheckAsync(ScreenBody body, User carrier, CancellationToken ct)
    {
        var result = new ScreenChecked();
        var type = await FindTypeAsync(body.ContentType, result, ct);
        var roles = await ResolveRolesAsync(body.Roles, result, ct);

        if (type is not null)
        {
            result.ContentType = type.Name;
            var fields = NameFields(body.Fields, type, result);
            NameActions(body.Actions, type, result, await WorkflowsNamedAsync(body.Actions, ct));
            await JudgeRolesAsync(roles, fields, type, carrier, result, ct);
        }

        return result;
    }

    private async Task<ContentTypeDefinition?> FindTypeAsync(string name, ScreenChecked result, CancellationToken ct)
    {
        try
        {
            var type = await AccountContentTypes.ResolveAsync(session, name, ct);
            if (type is null)
                Add(result, "contentType", $"The content type '{ScreenShape.Quote(name)}' does not exist.");
            return type;
        }
        catch (AmbiguousContentTypeException ambiguous)
        {
            Add(result, "contentType", ambiguous.Message);
            return null;
        }
    }

    private static bool Add(ScreenChecked result, string property, string message)
    {
        if (result.Errors.Count >= ScreenLimits.ErrorsReported)
            return false;

        result.Errors.Add((property, message));
        return true;
    }

    private async Task<List<Role>> ResolveRolesAsync(IEnumerable<string> entries, ScreenChecked result, CancellationToken ct)
    {
        var wanted = entries.Select(e => e.Trim()).ToList();
        var ids = wanted.Where(e => RoleReferences.IsId(e, out _)).Select(Guid.Parse).Distinct().ToList();
        var names = wanted.Where(e => !RoleReferences.IsId(e, out _)).Distinct(StringComparer.Ordinal).ToList();

        var byId = ids.Count == 0
            ? []
            : await RoleScope.In(session.Query<Role>(), tenant.Slug).Where(r => r.Id.In(ids)).ToListAsync(ct);
        var byName = names.Count == 0
            ? []
            : (await RoleScope.In(session.Query<Role>(), tenant.Slug).Where(r => r.Name.In(names)).ToListAsync(ct))
                .OrderBy(r => r.IsPlatform).ToList();

        var roles = new List<Role>();
        foreach (var entry in wanted)
        {
            var role = RoleReferences.IsId(entry, out var id)
                ? byId.FirstOrDefault(r => r.Id == id)
                : byName.FirstOrDefault(r => string.Equals(r.Name, entry, StringComparison.Ordinal));

            if (role is null)
                Add(result, "roles", $"No role '{ScreenShape.Quote(entry)}' exists in this tenant.");
            else if (!roles.Any(r => r.Id == role.Id))
                roles.Add(role);
        }

        result.RoleIds.AddRange(roles.Select(r => r.Id.ToString()));
        return roles;
    }

    private static List<FieldDefinition> NameFields(List<ScreenFieldBody> asked, ContentTypeDefinition type, ScreenChecked result)
    {
        var found = new List<FieldDefinition>();
        foreach (var field in asked)
        {
            if (type.Fields.FieldNamed(field.Name) is not { } declared)
            {
                Add(result, "fields", $"'{field.Name}' is not a field of the content type '{type.Name}'.");
                continue;
            }

            found.Add(declared);
            result.Fields.Add(new ScreenField { Name = declared.Name, Label = field.Label?.Trim() });
        }

        return found;
    }

    private async Task<Dictionary<string, List<WorkflowDefinition>>> WorkflowsNamedAsync(
        IEnumerable<ScreenActionBody> actions, CancellationToken ct)
    {
        var names = actions.Where(a => a.Kind == ScreenActionKinds.Workflow).Select(a => a.Target.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return [];

        var found = await session.Query<WorkflowDefinition>().Where(w => w.Name.In(names)).ToListAsync(ct);
        return found.GroupBy(w => w.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    private static void NameActions(
        List<ScreenActionBody> asked, ContentTypeDefinition type, ScreenChecked result,
        Dictionary<string, List<WorkflowDefinition>> workflows)
    {
        foreach (var action in asked)
        {
            var named = action.Target.Trim();
            var (problem, target) = action.Kind == ScreenActionKinds.Transition
                ? TransitionProblem(type, named)
                : (WorkflowProblem(type, named, workflows), named);

            if (problem is not null)
            {
                Add(result, "actions", $"Action '{action.Name}': {problem}");
                continue;
            }

            result.Actions.Add(new ScreenAction { Name = action.Name, Label = action.Label.Trim(), Kind = action.Kind, Target = target });
        }
    }

    /// <summary>Why the type has no such transition, or null, with the transition in the spelling the type declares.</summary>
    private static (string? Problem, string Target) TransitionProblem(ContentTypeDefinition type, string target)
    {
        if (type.Lifecycle is null)
            return ($"the content type '{type.Name}' declares no lifecycle, so it has no transition '{ScreenShape.Quote(target)}'.", target);

        var declared = type.Lifecycle.Transitions.FirstOrDefault(
            t => string.Equals(t.Name, target, StringComparison.OrdinalIgnoreCase));
        return declared is null
            ? ($"the content type '{type.Name}' has no transition '{ScreenShape.Quote(target)}'.", target)
            : (null, declared.Name);
    }

    private static string? WorkflowProblem(
        ContentTypeDefinition type, string target, Dictionary<string, List<WorkflowDefinition>> workflows)
    {
        if (!workflows.TryGetValue(target, out var named) || named.Count == 0)
            return $"no workflow is named '{ScreenShape.Quote(target)}'.";

        if (named.Count > 1)
            return $"{named.Count} workflows are named '{ScreenShape.Quote(target)}', so the screen cannot tell which to run. Rename all but one.";

        return WorkflowTriggers.ContentTypes(named[0]).Contains(type.Name, StringComparer.Ordinal)
            ? null
            : $"the workflow '{ScreenShape.Quote(target)}' does not run on entries of type '{type.Name}'.";
    }

    private async Task JudgeRolesAsync(
        List<Role> roles, List<FieldDefinition> fields, ContentTypeDefinition type, User carrier,
        ScreenChecked result, CancellationToken ct)
    {
        if (fields.Count == 0)
            return;

        foreach (var role in roles)
        {
            if (result.Errors.Count >= ScreenLimits.ErrorsReported)
                return;

            await JudgeRoleAsync(role, fields, type, carrier, result, ct);
        }
    }

    private async Task JudgeRoleAsync(
        Role role, List<FieldDefinition> fields, ContentTypeDefinition type, User carrier,
        ScreenChecked result, CancellationToken ct)
    {
        // Made for this role and this request, never the shared resolver: nothing pinned here may reach its cache.
        var resolver = new PermissionResolver(session, conditions, tenant, envelope, loggers.CreateLogger<PermissionResolver>());
        await resolver.PinRolesAsync(carrier, [role], ct);

        if (!await resolver.CanPerformActionAsync(carrier, type.Name, "read", null, ct))
        {
            Add(result, "roles", $"The role '{role.Name}' has no Read rule on '{type.Name}', so it reads nothing there.");
            return;
        }

        var judge = new SensitivityService(session, configuration, tenant, resolver) { PinnedRoles = [role] };
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", carrier.Id.ToString())], "screen-save"));
        foreach (var field in fields)
        {
            if (!await judge.MayReadFieldAsync(type.Name, field, null, principal, ct)
                && !Add(result, "fields", $"The role '{role.Name}' cannot read the field '{field.Name}' of '{type.Name}'."))
            {
                return;
            }
        }
    }
}
