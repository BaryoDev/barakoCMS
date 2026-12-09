using System.Security.Claims;
using System.Text.RegularExpressions;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// Who a run on the Schedule trigger acts as: the person who last saved the workflow, judged again
/// against what that person may do when each step of the run starts.
/// </summary>
/// <remarks>
/// A run on a clock has no entry and so no author, and it used to read as nobody. Now a definition
/// records its last saver (<see cref="WorkflowDefinition.LastSavedBy"/>), the run copies that user
/// when it is queued, and every attempt asks again whether that user still may do what the steps do.
/// Nothing is kept between attempts: the answer comes from the user, their membership and their roles
/// as the database holds them at that moment, never from the permission cache.
///
/// A definition with no saver, or one saved in another tenant than it sits in, has no identity, and
/// its runs read as nobody, as every scheduled run did before. Only a person is recorded. A service
/// principal can save a workflow, but it is not a user and holds no membership, so it records none.
/// </remarks>
internal static class ScheduledRunIdentity
{
    /// <summary>The user id of a person, or null for a service principal or a caller with no user.</summary>
    public static Guid? PersonOf(ClaimsPrincipal? caller) =>
        caller is null || ActingCaller.PrincipalIdOf(caller) is not null
            ? null
            : Guid.TryParse(caller.FindFirst("UserId")?.Value, out var id) && id != Guid.Empty ? id : null;

    /// <summary>
    /// Records who saved the definition and where. Called by every path that stores one a person
    /// wrote, after the checks and before the store. A caller that is not a person clears it, since
    /// the definition is no longer what the earlier saver wrote.
    /// </summary>
    public static void Stamp(WorkflowDefinition workflow, ClaimsPrincipal? caller, IQuerySession session)
    {
        var person = PersonOf(caller);
        workflow.LastSavedBy = person;
        workflow.LastSavedInTenant = person is null ? null : barakoCMS.Infrastructure.Multitenancy.TenantScopes.SlugFor(session.TenantId);
    }

    /// <summary>The user a run of this workflow queued in this tenant acts as, or null for nobody.</summary>
    public static Guid? SaverFor(WorkflowDefinition workflow, IQuerySession session) =>
        workflow.LastSavedBy is { } id
        && string.Equals(workflow.LastSavedInTenant, barakoCMS.Infrastructure.Multitenancy.TenantScopes.SlugFor(session.TenantId), StringComparison.Ordinal)
            ? id
            : null;

    /// <summary>Tells the template extractor whom a run reads references and datasets as. Nobody is left as it was.</summary>
    public static void Act(ITemplateVariableExtractor variables, Guid? runAs)
    {
        if (runAs is { } id && variables is IWorkflowActor actor) actor.RunAs = id;
    }

    /// <summary>
    /// Why the run may not go on, or null when its user still may do what the run's steps do.
    /// </summary>
    /// <remarks>
    /// Asked of every attempt, the undo of a step included, so a user who lost a right between two
    /// steps stops the second one and not only the first. The steps are judged together as a person
    /// saving them is: create, update and transition rights on each type they write, the capabilities
    /// they name, and read of everything a query or a template dataset reads. The permission
    /// resolver is the one that has no cache, so a role removed a moment ago is not still held.
    /// </remarks>
    public static async Task<string?> RefusalAsync(
        IServiceProvider services, WorkflowRun run, Guid userId, CancellationToken ct)
    {
        var session = services.GetRequiredService<IDocumentSession>();
        var user = await session.LoadAsync<User>(userId, ct);
        if (user is null) return Refused("no longer exists.");
        if (AccountBlock.Is(user)) return Refused("is blocked.");
        if (await TenantDenialAsync(session, user, services.GetService<TenancyOptions>(), ct) is { } denial) return Refused(denial);

        var missing = await WorkflowSaveRights.MissingAsync(
            session, services.GetRequiredService<PermissionResolver>(), services.GetRequiredService<IWorkflowPluginRegistry>(),
            PrincipalOf(user.Id), DefinitionOf(run), ct, services.GetService<barakoCMS.Core.Interfaces.ISensitivityService>());

        return missing.Count == 0
            ? null
            : Refused("no longer holds what the steps need. " + string.Join(" ", missing.Select(AsRunWording)));
    }

    /// <summary>
    /// The caller a step's checks run for: a principal that carries only the user's id, which is all
    /// the stored-roles lookups of the sensitivity and permission services read. Nobody for no user.
    /// </summary>
    public static ClaimsPrincipal PrincipalOf(Guid? userId) =>
        userId is { } id
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("UserId", id.ToString())], nameof(ScheduledRunIdentity)))
            : new ClaimsPrincipal(new ClaimsIdentity());

    /// <summary>
    /// A save check's sentence said of a run: the save check speaks to the person saving ("You cannot
    /// create 'X' entries, so you cannot save a workflow that does."), and the person reading a failed
    /// run is not that person.
    /// </summary>
    internal static string AsRunWording(string message)
    {
        const string who = "The user this workflow runs as";
        var text = message
            .Replace("You cannot ", who + " can no longer ", StringComparison.Ordinal)
            .Replace("You do not hold ", who + " no longer holds ", StringComparison.Ordinal)
            .Replace("Who is saving this could not be found.", who + " could not be found.", StringComparison.Ordinal)
            .Replace("needs more than you may do.", "needs more than this user may do now.", StringComparison.Ordinal)
            .Replace("a workflow you save", "this workflow", StringComparison.Ordinal);
        text = Regex.Replace(text, @", so you cannot save a workflow with a (\w+) action\.", ", which a $1 action needs.");
        return Regex.Replace(text, @", so you cannot save a workflow( that (does|runs it))?\.", ".");
    }

    /// <summary>
    /// Why an UpdateField step of a run that acts as a user may not write the entry it names, or null
    /// when it may. Asked for each target entry, since a rule's conditions are read against the entry,
    /// with the same resolver that has no cache.
    /// </summary>
    /// <remarks>
    /// The user needs the update right on that entry and the field in the update field set for it, as
    /// a request to update the entry asks. A write to Status is held to what a request to change
    /// status is: the type must not declare a lifecycle, which moves only by a named transition, and
    /// a Transition step is the step that does that and asks for the transition right.
    /// </remarks>
    public static async Task<string?> UpdateRefusalAsync(
        PermissionResolver? rights, IQuerySession session, Guid userId, barakoCMS.Models.Content target, string field, CancellationToken ct)
    {
        const string who = "The user this workflow runs as";
        var user = await session.LoadAsync<User>(userId, ct);
        if (rights is null || user is null) return $"{who} could not be checked, so the entry was not changed.";

        var type = target.ContentType;
        if (!await rights.CanPerformActionAsync(user, type, "update", target, ct))
            return $"{who} can no longer update this '{type}' entry, so it was not changed.";

        if (field.Equals("Status", StringComparison.OrdinalIgnoreCase))
        {
            var definition = await AccountContentTypes.ResolveAsync(session, type, ct);
            return definition?.Lifecycle is null
                ? null
                : $"{who} may not set Status. " + barakoCMS.Features.Content.ChangeStatus.LifecycleGuard.StatusRefusal(type);
        }

        var name = field.StartsWith("data.", StringComparison.OrdinalIgnoreCase) ? field[5..] : field;
        return (await rights.FieldSetAsync(user, type, "update", target, ct)).Allows(name)
            ? null
            : $"{who} may no longer write the field '{name}' of this '{type}' entry, so it was not changed.";
    }

    private static string Refused(string reason) =>
        $"The run did not start. It acts as the user who last saved this workflow, and that user {reason}";

    /// <summary>
    /// The workflow as the run carries it, which is what the saver vouched for when the run was
    /// queued, and not as it is stored now.
    /// </summary>
    private static WorkflowDefinition DefinitionOf(WorkflowRun run) => new()
    {
        Id = run.WorkflowDefinitionId,
        Name = run.WorkflowName,
        TriggerContentType = run.ContentType,
        TriggerContentTypes = run.RunAsContentTypes is { Count: > 0 } types
            ? [.. types]
            : string.IsNullOrWhiteSpace(run.ContentType) ? [] : [run.ContentType],
        TriggerEvent = WorkflowEvents.Schedule,
        TriggerEvents = [WorkflowEvents.Schedule],
        Actions = [.. run.Actions.OrderBy(a => a.Ordinal).Select(a => new WorkflowAction
        {
            Type = a.ActionType,
            Parameters = a.Parameters ?? [],
            Compensate = a.Compensate,
        })],
    };

    /// <summary>
    /// The rule a token is issued under: the default tenant and a slug nobody registered have no
    /// membership model, and a registered tenant has to be active and the user an active member.
    /// </summary>
    internal static async Task<string?> TenantDenialAsync(
        IDocumentSession session, User user, TenancyOptions? tenancy, CancellationToken ct)
    {
        var slug = TenantScopes.SlugFor(session.TenantId);

        // First, as the token issuer does: in Multi mode the default partition and a slug with no
        // active tenant get no token, so a run in one acts as nobody who could sign in there.
        if (tenancy is not null && await tenancy.RefusesAsync(session, slug, ct))
            return "cannot be used in this tenant, which is not a registered, active tenant while Tenancy:Mode is Multi.";

        if (slug == Tenant.DefaultSlug) return null;

        var registered = await session.Query<Tenant>().FirstOrDefaultAsync(t => t.Slug == slug, ct);
        if (registered is null) return null;
        if (registered.Status != TenantStatus.Active) return "belongs to a tenant that is not active.";

        var member = await session.Query<Membership>()
            .AnyAsync(m => m.UserId == user.Id && m.TenantSlug == slug && m.Status == MembershipStatus.Active, ct);
        return member ? null : "has no active membership in this tenant.";
    }
}
