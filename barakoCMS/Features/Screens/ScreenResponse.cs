using System.Security.Claims;
using System.Text.Json.Serialization;
using barakoCMS.Core;
using barakoCMS.Core.Interfaces;
using barakoCMS.Core.Validation;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>
/// One screen as the console draws it. The property names are the ones <c>GET /api/modules</c> gives
/// each module screen (<c>ModuleScreenSummary</c>), so one renderer reads both. A stored screen is
/// sourced from a content type, so <c>route</c> is null, and the chart members are empty. A dashboard
/// names no content type and answers <c>tiles</c> and <c>parameters</c>.
/// </summary>
/// <param name="Kind"><c>list</c>, <c>form</c> or <c>dashboard</c>.</param>
/// <param name="Slug">Unique within the tenant.</param>
/// <param name="Title">The title, trimmed.</param>
/// <param name="ContentType">The content type the rows are read from and a form creates an entry of.</param>
/// <param name="Route">Always null: a stored screen reads its rows through <c>GET /api/contents</c>.</param>
/// <param name="Fields">The fields the caller may read, typed from the content type as it is now.</param>
/// <param name="Actions">The calls a person can make from the screen.</param>
/// <param name="Order">The position among the screens this caller sees, 0 to n-1, so a gap does not show that a screen is hidden.</param>
/// <param name="ChartType">Always null.</param>
/// <param name="XField">Always null.</param>
/// <param name="Series">Always empty.</param>
/// <param name="TotalsFields">Always empty.</param>
/// <param name="Links">Always empty.</param>
/// <param name="Parameters">Empty, except for a dashboard's date parameters.</param>
/// <param name="Stats">Always empty.</param>
internal sealed record ScreenResponse(
    string Kind,
    string Slug,
    string Title,
    string? ContentType,
    string? Route,
    IReadOnlyList<ScreenFieldResponse> Fields,
    IReadOnlyList<ScreenActionResponse> Actions,
    int Order,
    string? ChartType,
    string? XField,
    IReadOnlyList<ScreenSeriesResponse> Series,
    IReadOnlyList<string> TotalsFields,
    IReadOnlyList<ScreenLinkResponse> Links,
    IReadOnlyList<ScreenParameterResponse> Parameters,
    IReadOnlyList<ScreenStatResponse> Stats)
{
    /// <summary>The names of the roles the screen is for. Given only to a caller who manages screens, never to anybody else.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Roles { get; init; }

    /// <summary>A dashboard's tiles. Absent from a list or form, so their answer is the one it was before dashboards.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ScreenTileResponse>? Tiles { get; init; }
}

/// <summary>
/// One field. <paramref name="Label"/> is null when the console should show the name.
/// <paramref name="Options"/> is always empty: a stored screen takes its fields from a content type.
/// </summary>
internal sealed record ScreenFieldResponse(string Name, string Type, string? Label, IReadOnlyList<ScreenOptionResponse> Options);

/// <summary>An empty option, only so the shape matches a module screen's.</summary>
internal sealed record ScreenOptionResponse(string Value, string Label);

/// <summary>An empty link, only so the shape matches a module screen's.</summary>
internal sealed record ScreenLinkResponse(string Name, string Label, string Screen, IReadOnlyList<ScreenLinkValueResponse> Values);

/// <summary>An empty link value, only so the shape matches a module screen's.</summary>
internal sealed record ScreenLinkValueResponse(string Target, string Field);

/// <summary>An empty parameter, only so the shape matches a module screen's.</summary>
internal sealed record ScreenParameterResponse(
    string Name, string Type, string? Label, string? Default, bool Required, IReadOnlyList<ScreenOptionResponse> Choices, string? ChoicesRoute);

/// <summary>An empty stat tile, only so the shape matches a module screen's.</summary>
internal sealed record ScreenStatResponse(string Field, string? Label, string? Unit, string? PreviousField, string? GoodWhen);

/// <summary>An empty chart series, only so the shape matches a module screen's.</summary>
internal sealed record ScreenSeriesResponse(string Field, string? Label, string? Unit);

/// <summary>
/// One call a screen offers. <paramref name="Method"/> and <paramref name="Path"/> are the call itself,
/// so a client that ignores <paramref name="Kind"/> and <paramref name="Target"/> still works.
/// </summary>
/// <param name="Name">The action's name.</param>
/// <param name="Label">What the button says.</param>
/// <param name="Method"><c>PUT</c> for a transition, <c>POST</c> for a workflow.</param>
/// <param name="Path">
/// <c>/api/contents/{id}/status</c> for a transition (the body is <c>{ "transition": Target }</c>, the
/// console fills <c>{id}</c> from the row), and <c>/api/workflows/{workflow id}/run</c> for a
/// workflow (the body is <c>{ "entryId": the row's id }</c>).
/// </param>
/// <param name="Kind"><c>transition</c> or <c>workflow</c>.</param>
/// <param name="Target">The transition's name or the workflow's name.</param>
internal sealed record ScreenActionResponse(string Name, string Label, string Method, string Path, string Kind, string Target);

/// <summary>Who a screen is being drawn for. No principal is the admin view, which shows the screen as stored.</summary>
internal sealed record ScreenViewer(ClaimsPrincipal? Caller, bool MayRunWorkflows)
{
    public static ScreenViewer Admin { get; } = new(null, true);
}

/// <summary>Works out which screens a caller sees and what each one shows them.</summary>
internal sealed class ScreenReader(
    IQuerySession session, ISensitivityService sensitivity, IPermissionResolver permissions, TenantContext tenant)
{
    /// <summary>The ids of the live roles the caller holds in this tenant, as text, or none when the caller is not a user.</summary>
    public async Task<HashSet<string>> CallerRoleIdsAsync(ClaimsPrincipal caller, CancellationToken ct)
    {
        var held = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (await ActingCaller.LoadAsync(session, caller, ct) is not { } user)
            return held;

        var ids = await MembershipRoles.EffectiveRoleIdsAsync(session, user, tenant.Slug, ct);
        if (ids.Count == 0)
            return held;

        var live = await session.Query<Role>().Where(r => r.DeletedAt == null && r.Id.In(ids)).Select(r => r.Id).ToListAsync(ct);
        held.UnionWith(live.Select(id => id.ToString()));
        return held;
    }

    /// <summary>The screens in the tenant by order, then slug.</summary>
    public async Task<List<ScreenDefinition>> AllAsync(CancellationToken ct) =>
        (await session.Query<ScreenDefinition>().Take(ScreenLimits.ScreensPerTenant).ToListAsync(ct))
            .OrderBy(s => s.Order).ThenBy(s => s.Slug, StringComparer.Ordinal).ToList();

    public static bool IsFor(ScreenDefinition screen, HashSet<string> held) =>
        screen.RoleIds.Any(held.Contains);

    /// <summary>
    /// The screens as answered, in the order given and numbered 0 to n-1. Unknown fields are left out
    /// for anybody. For a caller the fields they may not read now, the actions their target no longer
    /// backs and a workflow action they may not run are left out too.
    /// </summary>
    public async Task<List<ScreenResponse>> RenderAsync(
        IReadOnlyList<ScreenDefinition> screens, ScreenViewer viewer, CancellationToken ct)
    {
        var types = await AccountContentTypes.ResolveManyAsync(
            session, screens.Where(s => s.Kind != ScreenKinds.Dashboard).Select(s => s.ContentType), ct);
        var workflows = await WorkflowIdsAsync(screens, viewer.Caller is not null, ct);
        var roleNames = viewer.Caller is null ? await RoleNamesAsync(session, screens, ct) : null;
        var queries = viewer.Caller is null ? await ScreenDashboardView.QueriesAsync(session, screens, ct) : null;

        var user = viewer.Caller is null ? null : await ActingCaller.LoadAsync(session, viewer.Caller, ct);
        var rendered = new List<ScreenResponse>();
        foreach (var screen in screens)
        {
            if (screen.Kind == ScreenKinds.Dashboard)
            {
                rendered.Add(ScreenDashboardView.Render(screen, rendered.Count, roleNames, queries));
                continue;
            }

            types.TryGetValue(screen.ContentType, out var type);

            // The type's own routes answer a caller with no Read rule on it with nothing. Without this
            // gate a role with no rule at all would get every field, since a role with no rules reads all.
            // The screen still answers, with no fields and no actions, as for a field the caller cannot read.
            if (type is not null && viewer.Caller is not null
                && (user is null || !await permissions.CanPerformActionAsync(user, type.Name, "read", null, ct)))
            {
                type = null;
            }

            rendered.Add(new ScreenResponse(
                screen.Kind, screen.Slug, screen.Title, screen.ContentType, null,
                await FieldsAsync(screen, type, viewer, ct),
                Actions(screen, type, viewer, workflows),
                rendered.Count, null, null, [], [], [], [], [])
            {
                Roles = roleNames is null ? null : screen.RoleIds.Select(id => roleNames.GetValueOrDefault(id, id)).ToList(),
            });
        }

        return rendered;
    }

    private async Task<List<ScreenFieldResponse>> FieldsAsync(
        ScreenDefinition screen, ContentTypeDefinition? type, ScreenViewer viewer, CancellationToken ct)
    {
        var shown = new List<ScreenFieldResponse>();
        if (type is null)
            return shown;

        foreach (var field in screen.Fields)
        {
            if (type.Fields.FieldNamed(field.Name) is not { } declared)
                continue;

            // The admin view is the screen as stored. Everybody else gets what they may read now, so a
            // later change to a field's level or a role's rule cannot widen what a screen shows.
            if (viewer.Caller is not null && !await sensitivity.MayReadFieldAsync(type.Name, declared, null, viewer.Caller, ct))
                continue;

            shown.Add(new ScreenFieldResponse(declared.Name, FieldTypeRegistry.CanonicalName(declared.Type) ?? declared.Type, field.Label, []));
        }

        return shown;
    }

    private static List<ScreenActionResponse> Actions(
        ScreenDefinition screen, ContentTypeDefinition? type, ScreenViewer viewer, Dictionary<string, Guid> workflows)
    {
        var offered = new List<ScreenActionResponse>();
        if (type is null)
            return offered;

        foreach (var action in screen.Actions)
        {
            if (action.Kind == ScreenActionKinds.Transition
                && type.Lifecycle?.Transitions.Any(t => string.Equals(t.Name, action.Target, StringComparison.OrdinalIgnoreCase)) == true)
            {
                offered.Add(new ScreenActionResponse(action.Name, action.Label, "PUT", "/api/contents/{id}/status", action.Kind, action.Target));
            }
            else if (action.Kind == ScreenActionKinds.Workflow && viewer.MayRunWorkflows
                && workflows.TryGetValue(action.Target, out var id))
            {
                offered.Add(new ScreenActionResponse(action.Name, action.Label, "POST", $"/api/workflows/{id}/run", action.Kind, action.Target));
            }
        }

        return offered;
    }

    /// <summary>
    /// The id of each workflow a screen names, for the names that belong to exactly one workflow. A caller is
    /// not offered a workflow that is switched off; the manager's view shows the screen as stored.
    /// </summary>
    private async Task<Dictionary<string, Guid>> WorkflowIdsAsync(IEnumerable<ScreenDefinition> screens, bool enabledOnly, CancellationToken ct)
    {
        var names = screens.SelectMany(s => s.Actions).Where(a => a.Kind == ScreenActionKinds.Workflow)
            .Select(a => a.Target).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
            return [];

        var found = await session.Query<WorkflowDefinition>().Where(w => w.Name.In(names) && (w.Enabled || !enabledOnly)).ToListAsync(ct);
        return found.GroupBy(w => w.Name, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single().Id, StringComparer.Ordinal);
    }

    /// <summary>The current name of each role the screens list. A role that is gone is not in the answer, so its id stays.</summary>
    internal static async Task<Dictionary<string, string>> RoleNamesAsync(
        IQuerySession session, IEnumerable<ScreenDefinition> screens, CancellationToken ct)
    {
        var ids = screens.SelectMany(s => s.RoleIds).Where(i => Guid.TryParse(i, out _)).Select(Guid.Parse).Distinct().ToList();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in ids.Chunk(500))
        {
            foreach (var role in await session.Query<Role>().Where(r => r.DeletedAt == null && r.Id.In(chunk)).ToListAsync(ct))
                names[role.Id.ToString()] = role.Name;
        }

        return names;
    }
}
