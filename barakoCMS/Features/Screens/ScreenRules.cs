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

    /// <summary>A dashboard's tiles as they are stored. Empty for a list or form.</summary>
    public List<ScreenTile> Tiles { get; } = [];

    /// <summary>A dashboard's parameters as they are stored. Empty for a list or form.</summary>
    public List<ScreenParameter> Parameters { get; } = [];

    /// <summary>The ids of the roles, once each, in the order they were given.</summary>
    public List<string> RoleIds { get; } = [];

    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// What the checks of one document ask the database once and share between its screens: the content
/// types, the roles and workflows by name, and what each pinned role may read. One context serves one
/// caller, one tenant and one moment, so it is made for a plan and dropped with it. A save checks one
/// screen and needs none.
/// </summary>
internal sealed class ScreenCheckContext
{
    internal Dictionary<string, (ContentTypeDefinition? Type, string? Problem)> Types { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, Role?> Roles { get; } = new(StringComparer.Ordinal);

    internal Dictionary<string, List<WorkflowDefinition>> Workflows { get; } = new(StringComparer.Ordinal);

    internal Dictionary<Guid, RoleReading> Readings { get; } = [];

    /// <summary>The live saved query of the tenant under each slug a dashboard names, or null when there is none.</summary>
    internal Dictionary<string, QueryDefinition?> Queries { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The slugs the document's own <c>queries</c> section holds, or null when the document has no such section or the
    /// check is a save's. It changes what is said of a tile whose query is missing, and nothing else.
    /// </summary>
    internal IReadOnlySet<string>? DocumentQueries { get; init; }

    /// <summary>Why a role cannot run a saved query, or null, for each role and query slug.</summary>
    internal Dictionary<(Guid Role, string Query), string?> Plans { get; } = [];
}

/// <summary>One role pinned for the checks, and its answers so far.</summary>
internal sealed class RoleReading(PermissionResolver resolver, SensitivityService judge, ClaimsPrincipal principal)
{
    internal PermissionResolver Resolver { get; } = resolver;

    internal SensitivityService Judge { get; } = judge;

    internal ClaimsPrincipal Principal { get; } = principal;

    internal Dictionary<string, bool> CanRead { get; } = new(StringComparer.Ordinal);

    internal Dictionary<(string Type, string Field), bool> MayRead { get; } = [];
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
    ILoggerFactory loggers,
    ScreenTileSources tileSources)
{
    /// <param name="context">What a document's checks share, or null for a check that stands alone, as a save does.</param>
    public async Task<ScreenChecked> CheckAsync(ScreenBody body, User carrier, CancellationToken ct, ScreenCheckContext? context = null)
    {
        context ??= new ScreenCheckContext();
        var result = new ScreenChecked();
        if (body.Kind == ScreenKinds.Dashboard)
        {
            await CheckDashboardAsync(body, carrier, result, context, ct);
            return result;
        }

        var type = await FindTypeAsync(body.ContentType ?? string.Empty, result, context, ct);
        var roles = await ResolveRolesAsync(body.Roles, result, context, ct);

        if (type is not null)
        {
            result.ContentType = type.Name;
            var fields = NameFields(body.Fields, type, result);
            NameActions(body.Actions, type, result, await WorkflowsNamedAsync(body.Actions, context, ct));
            await JudgeRolesAsync(roles, fields, type, carrier, result, context, ct);
        }

        return result;
    }

    private async Task CheckDashboardAsync(ScreenBody body, User carrier, ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        var roles = await ResolveRolesAsync(body.Roles, result, context, ct);
        result.Tiles.AddRange(ScreenTileShape.Tiles(body));
        result.Parameters.AddRange(ScreenTileShape.Parameters(body));
        await new ScreenTileRules(session, this, tileSources).CheckAsync(result.Tiles, roles, carrier, result, context, ct);
    }

    private async Task<ContentTypeDefinition?> FindTypeAsync(
        string name, ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        var (type, problem) = await LookupTypeAsync(name, context, ct);
        if (problem is not null)
        {
            Add(result, "contentType", problem);
        }

        return type;
    }

    /// <summary>The content type under a name as the aggregate finds it, or why not. Asked once per name of a document.</summary>
    internal async Task<(ContentTypeDefinition? Type, string? Problem)> LookupTypeAsync(
        string name, ScreenCheckContext context, CancellationToken ct)
    {
        if (!context.Types.TryGetValue(name, out var found))
        {
            try
            {
                var type = await AccountContentTypes.ResolveAsync(session, name, ct);
                found = (type, type is null ? $"The content type '{ScreenShape.Quote(name)}' does not exist." : null);
            }
            catch (AmbiguousContentTypeException ambiguous)
            {
                found = (null, ambiguous.Message);
            }

            context.Types[name] = found;
        }

        return found;
    }

    internal static bool Add(ScreenChecked result, string property, string message)
    {
        if (result.Errors.Count >= ScreenLimits.ErrorsReported)
            return false;

        result.Errors.Add((property, message));
        return true;
    }

    private async Task<List<Role>> ResolveRolesAsync(
        IEnumerable<string> entries, ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        var wanted = entries.Select(e => e.Trim()).ToList();
        await LoadRolesAsync(wanted.Where(e => !context.Roles.ContainsKey(e)).Distinct(StringComparer.Ordinal).ToList(), context, ct);

        var roles = new List<Role>();
        foreach (var entry in wanted)
        {
            var role = context.Roles[entry];
            if (role is null)
                Add(result, "roles", $"No role '{ScreenShape.Quote(entry)}' exists in this tenant.");
            else if (!roles.Any(r => r.Id == role.Id))
                roles.Add(role);
        }

        result.RoleIds.AddRange(roles.Select(r => r.Id.ToString()));
        return roles;
    }

    /// <summary>Looks up the entries a document has not asked about yet, by id or by name, and keeps each answer.</summary>
    private async Task LoadRolesAsync(List<string> entries, ScreenCheckContext context, CancellationToken ct)
    {
        if (entries.Count == 0)
        {
            return;
        }

        var ids = entries.Where(e => RoleReferences.IsId(e, out _)).Select(Guid.Parse).Distinct().ToList();
        var names = entries.Where(e => !RoleReferences.IsId(e, out _)).ToList();

        var byId = ids.Count == 0
            ? []
            : await RoleScope.In(session.Query<Role>(), tenant.Slug).Where(r => r.Id.In(ids)).ToListAsync(ct);
        var byName = names.Count == 0
            ? []
            : (await RoleScope.In(session.Query<Role>(), tenant.Slug).Where(r => r.Name.In(names)).ToListAsync(ct))
                .OrderBy(r => r.IsPlatform).ToList();

        var found = byId.Concat(byName).ToList();
        foreach (var entry in entries)
        {
            context.Roles[entry] = RoleFor(entry, found);
        }
    }

    /// <summary>
    /// The role an entry of a screen's <c>roles</c> finds among the live roles a tenant reaches. The entry is
    /// trimmed, one that reads as a GUID is a role id, and any other is a name matched exactly, with the
    /// tenant's own role ahead of a platform role of the same name. An entry the save route refuses on its
    /// shape (<see cref="ScreenShape.IsPlainText"/>) finds no role; the route and a plan never get that far
    /// with one, but an export asks about every stored role name. A document is applied by this, and an
    /// export writes a role by name only when this finds that role again.
    /// </summary>
    internal static Role? RoleFor(string entry, IEnumerable<Role> reachable)
    {
        if (!ScreenShape.IsPlainText(entry, ScreenLimits.RoleEntryLength))
            return null;

        var wanted = entry.Trim();
        return RoleReferences.IsId(wanted, out var id)
            ? reachable.FirstOrDefault(r => r.Id == id)
            : reachable.Where(r => string.Equals(r.Name, wanted, StringComparison.Ordinal)).MinBy(r => r.IsPlatform);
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
        IEnumerable<ScreenActionBody> actions, ScreenCheckContext context, CancellationToken ct)
    {
        var names = actions.Where(a => a.Kind == ScreenActionKinds.Workflow).Select(a => a.Target.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return [];

        var unknown = names.Where(n => !context.Workflows.ContainsKey(n)).ToList();
        if (unknown.Count > 0)
        {
            var found = await session.Query<WorkflowDefinition>().Where(w => w.Name.In(unknown)).ToListAsync(ct);
            var grouped = found.GroupBy(w => w.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            foreach (var name in unknown)
            {
                context.Workflows[name] = grouped.GetValueOrDefault(name) ?? [];
            }
        }

        return names.Where(context.Workflows.ContainsKey).ToDictionary(n => n, n => context.Workflows[n], StringComparer.Ordinal);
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
        ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        if (fields.Count == 0)
            return;

        foreach (var role in roles)
        {
            if (result.Errors.Count >= ScreenLimits.ErrorsReported)
                return;

            await JudgeRoleAsync(role, fields, type, carrier, result, context, ct);
        }
    }

    private async Task JudgeRoleAsync(
        Role role, List<FieldDefinition> fields, ContentTypeDefinition type, User carrier,
        ScreenChecked result, ScreenCheckContext context, CancellationToken ct)
    {
        var reading = await ReadingOfAsync(role, carrier, context, ct);
        if (!await CanReadAsync(reading, type, carrier, ct))
        {
            Add(result, "roles", $"The role '{role.Name}' has no Read rule on '{type.Name}', so it reads nothing there.");
            return;
        }

        foreach (var field in fields)
        {
            if (!await MayReadAsync(reading, type, field, ct)
                && !Add(result, "fields", $"The role '{role.Name}' cannot read the field '{field.Name}' of '{type.Name}'."))
            {
                return;
            }
        }
    }

    /// <summary>
    /// A resolver and a sensitivity service made for this role and this request, never the shared resolver:
    /// nothing pinned here may reach its cache. Kept in the context, so a role is pinned once per document.
    /// </summary>
    internal async Task<RoleReading> ReadingOfAsync(Role role, User carrier, ScreenCheckContext context, CancellationToken ct)
    {
        if (context.Readings.TryGetValue(role.Id, out var held))
            return held;

        var resolver = new PermissionResolver(session, conditions, tenant, envelope, loggers.CreateLogger<PermissionResolver>());
        await resolver.PinRolesAsync(carrier, [role], ct);
        var judge = new SensitivityService(session, configuration, tenant, resolver) { PinnedRoles = [role] };
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", carrier.Id.ToString())], "screen-save"));
        return context.Readings[role.Id] = new RoleReading(resolver, judge, principal);
    }

    internal static async Task<bool> CanReadAsync(RoleReading reading, ContentTypeDefinition type, User carrier, CancellationToken ct)
    {
        if (!reading.CanRead.TryGetValue(type.Name, out var can))
            reading.CanRead[type.Name] = can = await reading.Resolver.CanPerformActionAsync(carrier, type.Name, "read", null, ct);
        return can;
    }

    private static async Task<bool> MayReadAsync(RoleReading reading, ContentTypeDefinition type, FieldDefinition field, CancellationToken ct)
    {
        if (!reading.MayRead.TryGetValue((type.Name, field.Name), out var may))
            reading.MayRead[(type.Name, field.Name)] = may = await reading.Judge.MayReadFieldAsync(type.Name, field, null, reading.Principal, ct);
        return may;
    }
}
