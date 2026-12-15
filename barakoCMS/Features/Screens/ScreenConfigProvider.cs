using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Config;
using barakoCMS.Features.Roles;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Screens;

/// <summary>
/// The <c>screens</c> section: the list, form and dashboard screens a tenant stores, each under its slug.
/// </summary>
/// <remarks>
/// <para>
/// A screen's document is the body <c>PUT /api/screens/{slug}</c> takes, with its roles by name. A
/// document is held to the rules of that route and no others: the shape checks are
/// <see cref="ScreenShape"/>, the lookups are <see cref="ScreenRules"/>, and a store is
/// <see cref="ScreenSave"/>, so the plan refuses a screen with the route's own sentence. Every screen in
/// the document is checked on every plan and apply, whether or not it differs from what is stored.
/// </para>
/// <para>
/// A role is looked up by name among the roles the tenant reaches, and a name it lacks is an error,
/// never a skipped role. The section runs after the roles, permission rules and workflows, so a
/// screen may name one the same document creates. A stored screen the document leaves out is deleted,
/// destructively, as for workflows. The checks need a stored person, as the save route does, so a
/// document that holds a screen is refused for a caller who is not one.
/// </para>
/// <para>
/// A dashboard names saved queries by slug. The <c>queries</c> section runs before this one, so a tile may
/// name a query the same document creates, and a tile whose query neither the document nor the tenant has is
/// an error that names both. A document that holds a dashboard needs <c>manage_queries</c> as the save
/// route does, since the lookups say what a query reads.
/// </para>
/// </remarks>
internal sealed class ScreenConfigProvider(
    IDocumentSession session, ScreenRules rules, TenantContext tenant, ICallerCapabilities capabilities,
    barakoCMS.Features.Queries.ConfigQueryScope queryScope) : IConfigProvider
{
    public const string SectionName = "screens";

    /// <summary>Errors a plan lists. A screen past them is counted, not checked.</summary>
    public const int MaxErrors = 100;

    private sealed record Planned(ScreenConfigBody Body, ScreenChecked Check);

    /// <summary>What each screen of the last plan was checked to, so an apply writes what the plan reported.</summary>
    private readonly Dictionary<string, Planned> planned = new(StringComparer.Ordinal);

    private User? person;

    /// <summary>What the checks of one plan share between its screens.</summary>
    private ScreenCheckContext shared = new();

    public string Section => SectionName;

    public int Order => 450;

    public string ReadCapability => SystemCapabilities.ManageScreens;

    public string WriteCapability => SystemCapabilities.ManageScreens;

    public bool AppliesAsHost => false;

    public async Task<ConfigSectionExport?> ExportAsync(ConfigCaller caller, CancellationToken ct)
    {
        var stored = (await session.Query<ScreenDefinition>().ToListAsync(ct)).OrderBy(s => s.Slug, StringComparer.Ordinal).ToList();
        if (stored.Count == 0)
        {
            return null;
        }

        var names = await ScreenReader.RoleNamesAsync(session, stored, ct);
        var reachable = await RoleScope.In(session.Query<Role>(), tenant.Slug).ToListAsync(ct);
        var written = names.ToDictionary(n => n.Key, n => WrittenAs(n.Key, n.Value, reachable), StringComparer.OrdinalIgnoreCase);
        var platform = reachable.Where(r => r.IsPlatform).Select(r => r.Id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var documents = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var gaps = new List<string>();
        foreach (var screen in stored)
        {
            var held = screen.RoleIds.Where(names.ContainsKey).Select(id => written[id]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            gaps.AddRange(screen.RoleIds.Where(names.ContainsKey).Where(id => written[id] != names[id])
                .Select(id => IdGap(screen.Slug, names[id], platform.Contains(id))));
            var gone = screen.RoleIds.Count(id => !names.ContainsKey(id));
            if (held.Count == 0)
            {
                gaps.Add($"'{screen.Slug}': every role this screen was for is gone, so it is not exported.");
                continue;
            }

            if (gone > 0)
            {
                gaps.Add($"'{screen.Slug}': {gone} of the roles this screen was for are gone and are left out.");
            }

            documents[screen.Slug] = ConfigJson.ToElement(DocumentOf(screen, held));
        }

        return new ConfigSectionExport { Documents = documents, Gaps = gaps };
    }

    /// <summary>
    /// How a role is written in a document: by name when an apply finds this role under that name
    /// (<see cref="ScreenRules.RoleFor"/>), and otherwise by its id. That covers a role that shares its name with
    /// another the tenant reaches, a name with spaces at its ends, a name that reads as an id, and a name
    /// the save route refuses (over 100 characters, or holding a control or format character).
    /// </summary>
    private static string WrittenAs(string id, string name, IReadOnlyCollection<Role> reachable) =>
        ScreenRules.RoleFor(name, reachable) is { } found && string.Equals(found.Id.ToString(), id, StringComparison.OrdinalIgnoreCase)
            ? name
            : id.ToLowerInvariant();

    /// <summary>
    /// The gap line for a role written as its id. A platform role's id holds on this server, and a tenant
    /// role's only in this tenant, since an apply reaches the tenant's own roles and the platform roles.
    /// </summary>
    private static string IdGap(string slug, string name, bool platform) =>
        $"'{slug}': the role '{ScreenShape.Quote(name, ScreenLimits.RoleEntryLength)}' is written as its id, because its name does not find this role when the document is applied. "
        + (platform
            ? "The id is valid on this server only, so the document cannot be applied to another server without editing that role."
            : "The id is valid in this tenant only, so the document cannot be applied to another tenant without editing that role.");

    public async Task<ConfigSectionPlan> PlanAsync(
        IReadOnlyDictionary<string, JsonElement> desired, ConfigCaller caller, CancellationToken ct)
    {
        planned.Clear();
        shared = new ScreenCheckContext { DocumentQueries = queryScope.Slugs };
        if (desired.Count > ScreenLimits.ScreensPerTenant)
        {
            return new ConfigSectionPlan
            {
                Section = Section,
                Errors = [$"'{SectionName}' holds {desired.Count} screens, and a tenant holds at most {ScreenLimits.ScreensPerTenant}."],
            };
        }

        // The checks judge each role against a stored person, as a save does. A document that holds no
        // screen only removes them, which the delete route does for anybody who manages screens.
        var carrier = desired.Count > 0 ? await PersonOfAsync(caller.Principal, ct) : null;
        if (desired.Count > 0 && carrier is null)
        {
            return new ConfigSectionPlan { Section = Section, Refusals = [ScreenSave.PersonOnlyMessage] };
        }

        if (desired.Values.Any(IsDashboard) && !await HoldsQueriesAsync(caller, ct))
        {
            return new ConfigSectionPlan { Section = Section, Refusals = [ScreenSave.QueriesMessage] };
        }

        var stored = await StoredAsync(ct);
        var (valid, errors) = await CheckAllAsync(desired, carrier, ct);
        var live = (await ScreenReader.RoleNamesAsync(session, stored.Values, ct)).Keys;
        return new ConfigSectionPlan { Section = Section, Changes = Changes(valid, desired, stored, live), Errors = errors };
    }

    public async Task<IReadOnlyList<string>> ApplyAsync(ConfigSectionPlan plan, ConfigCaller caller, CancellationToken ct)
    {
        var writes = plan.Changes.Any(c => c.Desired is not null);
        var carrier = writes ? await PersonOfAsync(caller.Principal, ct) : null;
        if (writes && carrier is null)
        {
            return [ScreenSave.PersonOnlyMessage];
        }

        if (plan.Changes.Any(c => c.Desired is { } d && IsDashboard(d)) && !await HoldsQueriesAsync(caller, ct))
        {
            return [ScreenSave.QueriesMessage];
        }

        // Taken here and not in the plan: a plan with nothing to write, or with errors, never gets this far,
        // and the checks above hold nothing. The engine runs a plan that has changes as a write it rolls back,
        // so that plan takes the lock too, until the run ends.
        await ScreenSave.LockAsync(session, ct);
        var errors = new List<string>();
        var actor = caller.Principal ?? new ClaimsPrincipal();
        var stored = await StoredAsync(ct);
        if (CountAfter(plan, stored) is var count && count > ScreenLimits.ScreensPerTenant)
        {
            return [$"A tenant holds at most {ScreenLimits.ScreensPerTenant} screens, and this document would leave {count}."];
        }

        foreach (var change in plan.Changes)
        {
            stored.TryGetValue(change.Key, out var current);
            if (change.Desired is not { } document)
            {
                await DeleteAsync(current, actor, ct);
            }
            else if (await ReadyAsync(change.Key, document, carrier!, errors, ct) is { } ready)
            {
                await StoreAsync(change.Key, current, ready, carrier!, actor, ct);
            }
        }

        return errors;
    }

    /// <summary>How many screens the tenant holds once the plan is written, counted again under the lock.</summary>
    private static int CountAfter(ConfigSectionPlan plan, Dictionary<string, ScreenDefinition> stored)
    {
        var keys = new HashSet<string>(stored.Keys, StringComparer.Ordinal);
        foreach (var change in plan.Changes)
        {
            if (change.Desired is null)
            {
                keys.Remove(change.Key);
            }
            else
            {
                keys.Add(change.Key);
            }
        }

        return keys.Count;
    }

    /// <summary>Whether a document's screen names its kind as a dashboard, read as the strict reader reads a property name.</summary>
    private static bool IsDashboard(JsonElement document) =>
        document.ValueKind == JsonValueKind.Object
        && document.EnumerateObject().Any(p => p.Name.Equals("kind", StringComparison.OrdinalIgnoreCase)
            && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == ScreenKinds.Dashboard);

    private async Task<bool> HoldsQueriesAsync(ConfigCaller caller, CancellationToken ct) =>
        caller.Principal is { } principal && await capabilities.HoldsAsync(principal, SystemCapabilities.ManageQueries, ct);

    private async Task<User?> PersonOfAsync(ClaimsPrincipal? principal, CancellationToken ct) =>
        person ??= principal is null ? null : await ScreenSave.PersonAsync(session, principal, ct);

    private async Task<Dictionary<string, ScreenDefinition>> StoredAsync(CancellationToken ct) =>
        (await session.Query<ScreenDefinition>().ToListAsync(ct)).ToDictionary(s => s.Slug, StringComparer.Ordinal);

    /// <summary>
    /// Every screen of the document read and checked, in key order. The screens that pass, and the errors
    /// of the ones that do not: <see cref="MaxErrors"/> at most, then up to two lines that count the errors
    /// and the screens left out, so a list holds at most <see cref="MaxErrors"/> plus 2 lines.
    /// </summary>
    private async Task<(List<string> Valid, List<string> Errors)> CheckAllAsync(
        IReadOnlyDictionary<string, JsonElement> desired, User? carrier, CancellationToken ct)
    {
        var valid = new List<string>();
        var errors = new List<string>();
        var skipped = 0;
        foreach (var (key, document) in desired.OrderBy(d => d.Key, StringComparer.Ordinal))
        {
            if (errors.Count >= MaxErrors)
            {
                skipped++;
            }
            else if (await ReadyAsync(key, document, carrier!, errors, ct) is not null)
            {
                valid.Add(key);
            }
        }

        if (errors.Count > MaxErrors)
        {
            var more = errors.Count - MaxErrors;
            errors.RemoveRange(MaxErrors, more);
            errors.Add($"{more} more errors are not listed.");
        }

        if (skipped > 0)
        {
            errors.Add($"{skipped} more screens are not checked, since the errors above fill the list.");
        }

        return (valid, errors);
    }

    /// <summary>
    /// The screen read and checked, or null with the reasons added to <paramref name="errors"/>. A screen
    /// planned in this run is returned as it was checked.
    /// </summary>
    private async Task<Planned?> ReadyAsync(
        string key, JsonElement document, User carrier, List<string> errors, CancellationToken ct)
    {
        if (planned.TryGetValue(key, out var held))
        {
            return held;
        }

        var found = new List<string>();
        if (ScreenConfigReader.Read(key, document, found) is { } body)
        {
            found.AddRange(ShapeErrors(key, body).Select(e => Line(key, e.Property, e.Message)));
            if (found.Count == 0)
            {
                var check = await rules.CheckAsync(body, carrier, ct, shared);
                found.AddRange(check.Errors.Select(e => Line(key, e.Property, e.Message)));
                if (check.Ok)
                {
                    return planned[key] = new Planned(body, check);
                }
            }
        }

        errors.AddRange(found);
        return null;
    }

    /// <summary>What the save route's validator holds against the slug and the body, in its order.</summary>
    private static List<(string Property, string Message)> ShapeErrors(string key, ScreenBody body)
    {
        var errors = new List<(string Property, string Message)>();
        if (!ScreenShape.IsSlug(key))
        {
            errors.Add(("slug", ScreenShape.SlugMessage));
        }

        errors.AddRange(ScreenShape.Errors(body));
        if (body.Kind != ScreenKinds.Dashboard)
        {
            ScreenTileShape.ForeignErrors(body, errors);
        }

        return errors;
    }

    private static string Line(string key, string property, string message) => $"'{ScreenShape.Quote(key)}': {property}: {message}";

    private async Task StoreAsync(
        string key, ScreenDefinition? current, Planned ready, User carrier, ClaimsPrincipal actor, CancellationToken ct)
    {
        var screen = current ?? new ScreenDefinition { Id = Guid.NewGuid(), Slug = key, CreatedAt = DateTime.UtcNow };
        ScreenSave.Fill(screen, ready.Body, ready.Check, carrier.Id);
        session.Store(screen);
        await ScreenSave.RecordAsync(session, tenant.Slug, current is null ? "screen.created" : "screen.updated", screen, actor, ct);
    }

    private async Task DeleteAsync(ScreenDefinition? current, ClaimsPrincipal actor, CancellationToken ct)
    {
        if (current is null)
        {
            return;
        }

        session.Delete(current);
        await ScreenSave.RecordAsync(session, tenant.Slug, "screen.deleted", current, actor, ct);
    }

    private List<ConfigChange> Changes(
        List<string> valid, IReadOnlyDictionary<string, JsonElement> desired,
        Dictionary<string, ScreenDefinition> stored, IReadOnlyCollection<string> live)
    {
        var changes = new List<ConfigChange>();
        foreach (var key in valid)
        {
            if (!stored.TryGetValue(key, out var current))
            {
                changes.Add(new ConfigChange { Key = key, Kind = ConfigChangeKind.Create, Desired = desired[key], Summary = $"create screen '{key}'" });
            }
            else if (Differences(current, planned[key], live) is { Count: > 0 } parts)
            {
                changes.Add(new ConfigChange
                {
                    Key = key, Kind = ConfigChangeKind.Change, Desired = desired[key], Summary = $"change screen '{key}'", Details = parts,
                });
            }
        }

        changes.AddRange(stored.Keys.Where(k => !desired.ContainsKey(k)).Order(StringComparer.Ordinal).Select(k => new ConfigChange
        {
            Key = k, Kind = ConfigChangeKind.Destructive, Summary = $"delete screen '{k}'",
        }));

        return changes;
    }

    /// <summary>
    /// The parts of a stored screen the checked one changes. Roles are compared as the live roles a screen
    /// holds, so an id whose role is gone is never a difference.
    /// </summary>
    private static List<string> Differences(ScreenDefinition held, Planned wanted, IReadOnlyCollection<string> live)
    {
        var parts = new List<string>();
        var compared = new (string Name, bool Same)[]
        {
            ("title", string.Equals(held.Title, wanted.Body.Title.Trim(), StringComparison.Ordinal)),
            ("kind", string.Equals(held.Kind, wanted.Body.Kind, StringComparison.Ordinal)),
            ("content type", string.Equals(held.ContentType, wanted.Check.ContentType, StringComparison.Ordinal)),
            ("fields", ConfigJson.Same(held.Fields, wanted.Check.Fields)),
            ("actions", ConfigJson.Same(held.Actions, wanted.Check.Actions)),
            ("tiles", ConfigJson.Same(held.Tiles ?? [], wanted.Check.Tiles)),
            ("parameters", ConfigJson.Same(held.Parameters ?? [], wanted.Check.Parameters)),
            ("roles", RoleSet(held.RoleIds.Where(id => live.Contains(id, StringComparer.OrdinalIgnoreCase))).SequenceEqual(RoleSet(wanted.Check.RoleIds), StringComparer.Ordinal)),
            ("order", held.Order == wanted.Body.Order),
        };
        parts.AddRange(compared.Where(c => !c.Same).Select(c => $"{c.Name} changes"));
        return parts;
    }

    private static IEnumerable<string> RoleSet(IEnumerable<string> ids) =>
        ids.Select(id => id.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);

    /// <summary>The screen as the document writes it, with its roles by name.</summary>
    private static ScreenBody DocumentOf(ScreenDefinition screen, List<string> roles) => new()
    {
        Title = screen.Title,
        Kind = screen.Kind,
        ContentType = screen.ContentType.Length == 0 ? null : screen.ContentType,
        Fields = [.. screen.Fields.Select(f => new ScreenFieldBody { Name = f.Name, Label = f.Label })],
        Actions = [.. screen.Actions.Select(a => new ScreenActionBody { Name = a.Name, Label = a.Label, Kind = a.Kind, Target = a.Target })],
        Tiles = screen.Tiles is { Count: > 0 } tiles ? [.. tiles.Select(ScreenDashboardDocument.TileOf)] : null,
        Parameters = screen.Parameters is { Count: > 0 } parameters ? [.. parameters.Select(ScreenDashboardDocument.ParameterOf)] : null,
        Roles = roles,
        Order = screen.Order,
    };
}
