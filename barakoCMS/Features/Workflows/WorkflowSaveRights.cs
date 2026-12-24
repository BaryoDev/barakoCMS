using System.Security.Claims;
using System.Text.Json;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// What the user saving a workflow must hold for the content actions it carries.
/// </summary>
/// <remarks>
/// CreateContent, CreateEntry, CreateTask, Decision, UpdateField and Transition run as the system, with the permission checks skipped. Saving a
/// workflow is the one moment a person chooses what they do, so that person is asked then: they
/// need create on each type a CreateContent, CreateEntry, CreateTask or Decision action names, update on each type an
/// UpdateField action writes, and the transition right on each type
/// and transition a Transition action names. Without this, the ManageWorkflows capability would be
/// a way to write and move entries a role was never given. Actions inside a Conditional's branches
/// and compensations are read too.
///
/// A parameter that is a template (it holds <c>{{</c>) cannot be named at save time. For a
/// Transition that is refused, since the right is on a type and a name. The ContentType of a
/// Transition is required and checked on every run, so it is normally plain text.
/// </remarks>
internal static class WorkflowSaveRights
{
    /// <summary>The rights the user lacks, each said in a sentence. Empty when they hold them all.</summary>
    /// <param name="whole">
    /// Every workflow the tenant will hold once this is saved, for a ForEach whose target is saved
    /// in the same configuration document. Null reads the stored ones.
    /// </param>
    /// <param name="fieldWaits">
    /// Whether the field a Wait on EntryField names is judged. A save judges it. A run does not: its
    /// wait judges the field as the actor and as the saver whenever it reads it, and a field either of
    /// them may not read is a wait that is not met, which ends at its deadline.
    /// </param>
    public static async Task<List<string>> MissingAsync(
        IDocumentSession session, IPermissionResolver permissions, IWorkflowPluginRegistry registry,
        ClaimsPrincipal principal, WorkflowDefinition workflow, CancellationToken ct,
        barakoCMS.Core.Interfaces.ISensitivityService? sensitivity = null,
        IReadOnlyList<WorkflowDefinition>? whole = null, bool fieldWaits = true)
    {
        var missing = await OwnMissingAsync(session, permissions, registry, principal, workflow, ct, sensitivity, fieldWaits);

        // A ForEach starts its target's steps as the system, with the saver's rights checked nowhere
        // else, so the saver is held to what the target's own steps need, as if they had written it.
        foreach (var name in ForEachTargets.TargetsOf(workflow))
        {
            List<WorkflowDefinition> found = whole is not null
                ? [.. whole.Where(w => string.Equals(w.Name, name, StringComparison.Ordinal))]
                : [.. await session.Query<WorkflowDefinition>().Where(w => w.Name == name).ToListAsync(ct)];
            if (found.Count != 1 || string.Equals(found[0].Name, workflow.Name, StringComparison.Ordinal) || ForEachTargets.HasForEach(found[0]))
            {
                continue; // The save refuses these on its own.
            }

            var target = await OwnMissingAsync(session, permissions, registry, principal, found[0], ct, sensitivity, fieldWaits);
            missing.AddRange(target.Select(m => $"The workflow '{name}', which a ForEach step starts, needs more than you may do. {m}"));
        }

        return missing;
    }

    private static async Task<List<string>> OwnMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, IWorkflowPluginRegistry registry,
        ClaimsPrincipal principal, WorkflowDefinition workflow, CancellationToken ct,
        barakoCMS.Core.Interfaces.ISensitivityService? sensitivity, bool judgeFieldWaits)
    {
        var needs = Needs(workflow).ToList();
        var capabilities = CapabilityNeeds(registry, workflow).ToList();

        // A ForEach step of a workflow on a clock reads as a visitor, below, when no person is behind
        // the save: the run then has no identity. With a person it runs as them, so it is judged as them.
        var clock = ForEachTargets.RunsOnClock(workflow) && ScheduledRunIdentity.PersonOf(principal) is null;
        var queries = Flatten(workflow)
            .Where(a => string.Equals(a.Type, "Query", StringComparison.Ordinal) || (!clock && ForEachTargets.IsForEach(a)))
            .Select(a => a.Parameters.GetValueOrDefault("Query")?.Trim() ?? "")
            .Where(slug => slug.Length > 0 && !slug.Contains("{{"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var visitorQueries = !clock ? [] : Flatten(workflow)
            .Where(ForEachTargets.IsForEach)
            .Select(a => a.Parameters.GetValueOrDefault("Query")?.Trim() ?? "")
            .Where(slug => slug.Length > 0 && !slug.Contains("{{"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var templates = Flatten(workflow)
            .Where(a => string.Equals(a.Type, "Email", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Parameters.GetValueOrDefault(barakoCMS.Features.EmailTemplates.EmailTemplateRenderer.TemplateParameter)?.Trim() ?? "")
            .Where(name => name.Length > 0 && !name.Contains("{{"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var requests = RequestSlugs(workflow);
        var fieldWaits = judgeFieldWaits ? FieldWaits(workflow).ToList() : [];
        var linkTypes = LinkWaitTypes(workflow);
        var missing = new List<string>();
        if (needs.Count == 0 && capabilities.Count == 0 && queries.Count == 0 && visitorQueries.Count == 0 && templates.Count == 0 && requests.Count == 0
            && fieldWaits.Count == 0 && linkTypes.Count == 0 && !HasTemplatedRequest(workflow))
            return missing;

        User? user = null;
        if (Guid.TryParse(principal.FindFirst("UserId")?.Value, out var id))
            user = await session.LoadAsync<User>(id, ct);

        foreach (var (type, action, label) in needs.Distinct())
        {
            if (user is null || string.IsNullOrWhiteSpace(type) || type.Contains("{{") || action.Contains("{{")
                || !await permissions.CanPerformActionAsync(user, type, action, null, ct))
            {
                missing.Add(label);
            }
        }

        foreach (var (capability, label) in capabilities.Distinct())
        {
            if (user is null || !await permissions.HasCapabilityAsync(user.Id, capability, ct))
                missing.Add(label);
        }

        missing.AddRange(await WaitFieldsMissingAsync(session, sensitivity, principal, user, fieldWaits, ct));
        missing.AddRange(await LinkWaitsMissingAsync(permissions, user, linkTypes, ct));
        missing.AddRange(await QueriesMissingAsync(session, permissions, sensitivity, user, queries, ct));
        missing.AddRange(await VisitorQueriesMissingAsync(session, permissions, sensitivity, visitorQueries, ct));

        missing.AddRange(await TemplateDatasetsMissingAsync(session, permissions, sensitivity, user, templates, ct));
        missing.AddRange(await RequestGrantsMissingAsync(session, permissions, sensitivity, principal, user, workflow, requests, ct));
        missing.AddRange(await TemplatedRequestMissingAsync(session, permissions, sensitivity, principal, user, workflow, missing, ct));
        return missing;
    }

    /// <summary>
    /// A Query step reads as the user behind the event, not as whoever saved it. This check holds
    /// only at save: it judges the saver, so an author cannot name a field they may not read. It
    /// does not bind later runs, which check again as the event's actor, and a query saved or
    /// changed after the workflow is checked only then.
    /// </summary>
    private static async Task<List<string>> QueriesMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        User? user, List<string> queries, CancellationToken ct)
    {
        var missing = new List<string>();
        if (queries.Count == 0) return missing;

        var runner = new barakoCMS.Infrastructure.Connectors.QueryRunner(session, permissions, sensitivity);
        foreach (var slug in queries)
        {
            var saved = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct);
            if (saved is null) continue;

            string? refusal = user is null
                ? "Who is saving this could not be found."
                : await ((barakoCMS.Infrastructure.Connectors.IContextQueryRunner)runner).ValidateAsync(
                    saved, new barakoCMS.Infrastructure.Connectors.QueryRunContext(null) { AsActor = true, Actor = user.Id }, ct);

            if (refusal is not null)
                missing.Add($"You cannot read everything the saved query '{slug}' reads, so you cannot save a workflow that runs it. {refusal}");
        }

        return missing;
    }

    /// <summary>
    /// The entry of a run on a clock has no author, so when no person's save is behind it (a service
    /// principal saved it, so no saver is recorded) its ForEach reads as nobody: a visitor, who reads
    /// only what a type marks Public. Judged as that and not as the saver, or the saver's own rights
    /// would let a query through that every run then refuses. When a person saves it, the run acts as
    /// that person and the query is judged as them, in <see cref="QueriesMissingAsync"/>.
    /// </summary>
    private static async Task<List<string>> VisitorQueriesMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        List<string> queries, CancellationToken ct)
    {
        var missing = new List<string>();
        if (queries.Count == 0) return missing;

        var visitor = new barakoCMS.Infrastructure.Connectors.QueryRunner(session, permissions, sensitivity);
        foreach (var slug in queries)
        {
            var saved = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct);
            if (saved is null) continue;

            var refusal = await ((barakoCMS.Infrastructure.Connectors.IContextQueryRunner)visitor).ValidateAsync(
                saved, new barakoCMS.Infrastructure.Connectors.QueryRunContext(null) { AsActor = true, Actor = Guid.Empty }, ct);
            if (refusal is not null)
            {
                missing.Add($"A workflow that runs on a clock reads as a visitor, because no user is behind it, and a visitor cannot read everything the saved query '{slug}' reads, "
                            + $"so its ForEach step would fail on every run. {refusal}");
            }
        }

        return missing;
    }

    /// <summary>Whether a Request step names its request by a template, which the runner resolves from entry data at run time.</summary>
    private static bool HasTemplatedRequest(WorkflowDefinition workflow) =>
        Flatten(workflow).Any(a => string.Equals(a.Type, "Request", StringComparison.OrdinalIgnoreCase)
            && (a.Parameters.GetValueOrDefault("Request") ?? "").Contains("{{"));

    /// <summary>
    /// A templated slug can name any request of the tenant, so each request whose connector has
    /// grants is checked as if the step named it: the same function, so the same checks in the
    /// same order. A tenant with no granted connector asks for nothing, so a workflow written
    /// before grants existed still saves. What a plain slug already reported is not said twice.
    /// </summary>
    private static async Task<List<string>> TemplatedRequestMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        ClaimsPrincipal principal, User? user, WorkflowDefinition workflow, List<string> already, CancellationToken ct)
    {
        if (!HasTemplatedRequest(workflow)) return [];

        var granted = (await session.Query<Connector>().ToListAsync(ct))
            .Where(c => c.AllowedFields is { Count: > 0 })
            .Select(c => c.Slug)
            .ToHashSet(StringComparer.Ordinal);
        if (granted.Count == 0) return [];

        // Deleted requests are included, for the reason RequestGrantsMissingAsync gives.
        var slugs = (await session.Query<RequestDefinition>().ToListAsync(ct))
            .Where(r => granted.Contains(r.ConnectorSlug))
            .Select(r => r.Slug)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(slug => slug, StringComparer.Ordinal)
            .ToList();
        var found = await RequestGrantsMissingAsync(session, permissions, sensitivity, principal, user, workflow, slugs, ct);
        return found.Where(m => !already.Contains(m)).ToList();
    }

    /// <summary>The requests a workflow sends, by plain slug: those of its Request steps and of its polling Waits.</summary>
    private static List<string> RequestSlugs(WorkflowDefinition workflow) =>
        Flatten(workflow)
            .Where(a => string.Equals(a.Type, "Request", StringComparison.OrdinalIgnoreCase) || PollWaitTrigger.IsPoll(a))
            .Select(a => a.Parameters.GetValueOrDefault("Request")?.Trim() ?? "")
            .Where(slug => slug.Length > 0 && !slug.Contains("{{"))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>The Job of each polling Wait that sends this request, which is sent with it.</summary>
    private static IEnumerable<string?> PollJobsOf(WorkflowDefinition workflow, string slug) =>
        Flatten(workflow)
            .Where(a => PollWaitTrigger.IsPoll(a) && a.Parameters.GetValueOrDefault("Request")?.Trim() == slug)
            .Select(a => a.Parameters.GetValueOrDefault(PollWaitTrigger.JobParameter))
            // One too long to scan is refused by the validator.
            .Where(job => job is not { Length: > TemplateHoles.MaxScanLength });

    /// <summary>
    /// A Request step sends what its connector was granted, as the system, so the saver is asked
    /// then, as for a Query step: they must be able to read each granted field a template of the
    /// request names, on each type the workflow triggers on. Without a way to ask, they cannot.
    /// </summary>
    private static async Task<List<string>> RequestGrantsMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        ClaimsPrincipal principal, User? user, WorkflowDefinition workflow, List<string> requests, CancellationToken ct)
    {
        var missing = await RequestWithoutMissingAsync(session, requests, ct);
        var types = workflow.TriggerContentTypes.Append(workflow.TriggerContentType)
            .Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var slug in requests)
        {
            // A deleted request is judged as a live one. A restore brings it back under the workflow
            // this saves, so skipping it here would let a workflow through that sends granted fields
            // its saver may not read once the request returns.
            var request = await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug, ct);
            var connector = request is null
                ? null
                : await session.Query<Connector>().FirstOrDefaultAsync(c => c.Slug == request.ConnectorSlug, ct);
            if (request is null || connector?.AllowedFields is not { Count: > 0 }) continue;

            var grants = barakoCMS.Infrastructure.Connectors.ConnectorGrants.SetOf(connector.AllowedFields);
            var templates = request.HeaderTemplates.Values.Append(request.PathTemplate).Append(request.BodyTemplate)
                .Concat(PollJobsOf(workflow, slug)).ToList();
            missing.AddRange(await QueryRowsMissingAsync(session, permissions, sensitivity, user, request, connector, templates, ct));
            foreach (var type in types)
            {
                var schema = await AccountContentTypes.ResolveAsync(session, type, ct);
                if (schema is null) continue;

                foreach (var name in templates.SelectMany(t => barakoCMS.Infrastructure.Connectors.ConnectorGrants.GrantedReads(t, schema, grants)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var field = schema.Fields.First(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (sensitivity is null || !await sensitivity.MayReadFieldAsync(schema.Name, field, null, principal, ct))
                    {
                        missing.Add($"You cannot read '{schema.Name}.{field.Name}', which the {(connector.DeletedAt is null ? "connector" : "deleted connector")} '{connector.Slug}' is granted and the {(request.DeletedAt is null ? "request" : "deleted request")} '{slug}' sends, so you cannot save a workflow that runs it.");
                    }
                }
            }
        }

        return missing;
    }

    /// <summary>
    /// A request whose templates hold <c>{{query.*}}</c> holes runs its query as nobody, which a query
    /// with a without clause refuses, so the run would always fail. Refused here, whether or not the
    /// connector has grants, with the reason the run gives.
    /// </summary>
    private static async Task<List<string>> RequestWithoutMissingAsync(
        IDocumentSession session, List<string> requests, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var slug in requests)
        {
            var request = await session.Query<RequestDefinition>().FirstOrDefaultAsync(r => r.Slug == slug, ct);
            if (request is null || string.IsNullOrWhiteSpace(request.QuerySlug)) continue;

            var templates = request.HeaderTemplates.Values.Append(request.PathTemplate).Append(request.BodyTemplate);
            if (!templates.Any(t => t is not null && t.Contains("query.", StringComparison.OrdinalIgnoreCase))) continue;

            var queryslug = request.QuerySlug.Trim();
            var saved = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == queryslug && q.DeletedAt == null, ct);
            if (saved?.Without is null) continue;

            missing.Add($"The saved query '{queryslug}', which the request '{slug}' sends rows of, cannot run there, "
                        + $"so you cannot save a workflow that runs it. {barakoCMS.Infrastructure.Connectors.QueryRunner.WithoutNeedsAReader}");
        }

        return missing;
    }

    /// <summary>
    /// A request whose templates hold <c>{{query.*}}</c> holes sends the rows of its query, and with
    /// grants those rows carry granted fields. The saver must be able to read all the query reads,
    /// as for a Query step, including a followed reference field on the type it points at. A query
    /// that cannot be found or judged refuses, since nothing says what it would send.
    /// </summary>
    private static async Task<List<string>> QueryRowsMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        User? user, RequestDefinition request, Connector connector, List<string?> templates, CancellationToken ct)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(request.QuerySlug)
            || !templates.Any(t => t is not null && t.Contains("query.", StringComparison.OrdinalIgnoreCase)))
        {
            return missing;
        }

        var slug = request.QuerySlug.Trim();
        var saved = await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct);
        string? refusal;
        if (saved is null)
        {
            refusal = "That query could not be found.";
        }
        else if (user is null)
        {
            refusal = "Who is saving this could not be found.";
        }
        else
        {
            var runner = new barakoCMS.Infrastructure.Connectors.QueryRunner(session, permissions, sensitivity);
            refusal = await ((barakoCMS.Infrastructure.Connectors.IContextQueryRunner)runner).ValidateAsync(
                saved, new barakoCMS.Infrastructure.Connectors.QueryRunContext(null) { AsActor = true, Actor = user.Id }, ct);
        }

        if (refusal is not null)
        {
            missing.Add($"You cannot read everything the saved query '{slug}' reads, which the {(request.DeletedAt is null ? "request" : "deleted request")} '{request.Slug}' sends "
                        + $"through the {(connector.DeletedAt is null ? "connector" : "deleted connector")} '{connector.Slug}', so you cannot save a workflow that runs it. {refusal}");
        }

        return missing;
    }

    /// <summary>
    /// The datasets of every template an Email step names are read as the template's fields are:
    /// the saver must be able to read what each one reads, as for a Query step.
    /// </summary>
    private static async Task<List<string>> TemplateDatasetsMissingAsync(
        IDocumentSession session, IPermissionResolver permissions, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity,
        User? user, List<string> templates, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var name in templates)
        {
            var template = await barakoCMS.Features.EmailTemplates.EmailTemplateRenderer.FindAsync(session, name, ct);
            if (template is null) continue;

            var (datasets, problem) = barakoCMS.Features.EmailTemplates.EmailTemplateRenderer.DatasetsOf(template.Data);
            if (problem is not null) missing.Add($"The email template '{name}' cannot be sent by a workflow you save. {problem}");
            foreach (var refusal in await TemplateDatasetRights.RefusalsAsync(session, permissions, sensitivity, user, datasets, ct))
                missing.Add($"The email template '{name}' cannot be sent by a workflow you save. {refusal}");
        }

        return missing;
    }

    /// <summary>
    /// An action can name a capability in its metadata. Saving a workflow that carries it asks the
    /// saver for that capability, since the action runs as the system and checks no one at run time.
    /// </summary>
    private static IEnumerable<(string Capability, string Label)> CapabilityNeeds(
        IWorkflowPluginRegistry registry, WorkflowDefinition workflow)
    {
        foreach (var action in Flatten(workflow))
        {
            var capability = registry.GetActionMetadata(action.Type)?.RequiredCapability;
            if (!string.IsNullOrWhiteSpace(capability))
                yield return (capability, $"You do not hold the '{capability}' capability, so you cannot save a workflow with a {action.Type} action.");
        }
    }

    internal static IEnumerable<(string Type, string Action, string Label)> Needs(WorkflowDefinition workflow)
    {
        foreach (var action in Flatten(workflow))
        {
            var type = action.Parameters.GetValueOrDefault("ContentType")?.Trim() ?? "";
            if (string.Equals(action.Type, "CreateContent", StringComparison.OrdinalIgnoreCase))
            {
                yield return (type, "create", $"You cannot create '{type}' entries, so you cannot save a workflow that does.");
            }
            else if (string.Equals(action.Type, "CreateEntry", StringComparison.OrdinalIgnoreCase))
            {
                yield return (type, "create", $"You cannot create '{type}' entries, so you cannot save a workflow that does.");
            }
            else if (string.Equals(action.Type, "CreateTask", StringComparison.OrdinalIgnoreCase))
            {
                // The action defaults to a "Task" type when none is given.
                var created = action.Parameters.TryGetValue("ContentType", out var named) ? named.Trim() : "Task";
                yield return (created, "create", $"You cannot create '{created}' entries, so you cannot save a workflow that does.");
            }
            else if (string.Equals(action.Type, "Decision", StringComparison.OrdinalIgnoreCase))
            {
                // The step makes a task entry of TaskType, "Task" when none is named, as CreateTask does.
                var made = action.Parameters.TryGetValue("TaskType", out var taskType) ? taskType.Trim() : "Task";
                yield return (made, "create", $"You cannot create '{made}' entries, so you cannot save a workflow that does.");
            }
            else if (string.Equals(action.Type, "UpdateField", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var need in UpdateNeeds(workflow, action, type)) yield return need;
            }
            else if (string.Equals(action.Type, "Wait", StringComparison.OrdinalIgnoreCase)
                && action.Parameters.GetValueOrDefault("Target") is { } target
                && !string.IsNullOrWhiteSpace(target)
                && !string.Equals(target.Trim(), "subject", StringComparison.OrdinalIgnoreCase))
            {
                // A Wait on another entry tells its author whether that entry reaches a state, and when.
                yield return (type, "read", $"You cannot read '{type}' entries, so you cannot save a workflow that waits on one.");
            }
            else if (string.Equals(action.Type, "Transition", StringComparison.OrdinalIgnoreCase))
            {
                var name = action.Parameters.GetValueOrDefault("Transition")?.Trim() ?? "";
                yield return (type, PermissionResolver.TransitionActionPrefix + name,
                    $"You cannot make the '{name}' transition on '{type}' entries, so you cannot save a workflow that does.");
            }
        }
    }

    /// <summary>
    /// The fields a Wait on EntryField names, each with the types it can watch: the ContentType of its
    /// Target, else each type the workflow triggers on, read as <see cref="UpdateNeeds"/> reads them. No
    /// type at all is refused, as an UpdateField with no type is.
    /// </summary>
    internal static IEnumerable<(List<string> Types, string Field, string? Literal)> FieldWaits(WorkflowDefinition workflow)
    {
        foreach (var action in Flatten(workflow))
        {
            if (!string.Equals(action.Type, "Wait", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(action.Parameters.GetValueOrDefault("Until")?.Trim(), EntryFieldWaitTrigger.KindName, StringComparison.Ordinal)
                || action.Parameters.GetValueOrDefault(EntryFieldWaitTrigger.FieldParameter)?.Trim() is not { Length: > 0 } field)
            {
                continue;
            }

            var target = action.Parameters.GetValueOrDefault("Target");
            var types = !string.IsNullOrWhiteSpace(target) && !string.Equals(target.Trim(), "subject", StringComparison.OrdinalIgnoreCase)
                ? [action.Parameters.GetValueOrDefault("ContentType")?.Trim() ?? ""]
                : workflow.TriggerContentTypes.Append(workflow.TriggerContentType)
                    .Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var equals = action.Parameters.GetValueOrDefault(EntryFieldWaitTrigger.EqualsParameter);
            yield return (types, field, string.IsNullOrWhiteSpace(equals) ? null : equals);
        }
    }

    /// <summary>
    /// The types a Wait on ActionLink with no other Target watches: each type the workflow triggers on. A wait
    /// on another entry is covered by <see cref="Needs"/>, which asks for the read right on its ContentType.
    /// </summary>
    private static List<string> LinkWaitTypes(WorkflowDefinition workflow)
    {
        var watched = Flatten(workflow).Any(a =>
            string.Equals(a.Type, "Wait", StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Parameters.GetValueOrDefault("Until")?.Trim(), ActionLinkWaitTrigger.KindName, StringComparison.Ordinal)
            && !WaitTargets.NamesAnotherEntry(a.Parameters.GetValueOrDefault("Target")));

        return !watched
            ? []
            : workflow.TriggerContentTypes.Append(workflow.TriggerContentType)
                .Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// A Wait on ActionLink tells its author that a link for a transition was answered, and the run refuses a
    /// transition the type does not declare, so the saver has to be one who may read each type it watches, as
    /// they have to for a Wait on another entry. The same sentence, for a type that is missing and one the
    /// saver may not read.
    /// </summary>
    private static async Task<List<string>> LinkWaitsMissingAsync(
        IPermissionResolver permissions, User? user, List<string> types, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var type in types)
        {
            if (user is null || !await permissions.CanPerformActionAsync(user, type, "read", null, ct))
            {
                missing.Add($"You cannot read '{type}' entries, so you cannot save a workflow that waits on one.");
            }
        }

        return missing;
    }

    /// <summary>
    /// What is wrong with the <c>Equals</c> of each Wait on a field, for each watched type that declares
    /// the field, said as the field says it on a write. Asked after the rights, so a person is told the
    /// type of a field only when they may read it on every type the wait can watch.
    /// </summary>
    public static async Task<List<string>> WaitValuesRefusedAsync(IDocumentSession session, WorkflowDefinition workflow, CancellationToken ct)
    {
        var refused = new List<string>();
        foreach (var (types, field, equals) in FieldWaits(workflow))
        {
            if (equals is null || equals.Contains("{{", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var definition in await DefinitionsOfAsync(session, types, ct))
            {
                var declared = definition.Fields.FirstOrDefault(f => f is not null && string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));
                if (declared is not null && EntryFieldValues.RefusalOf(declared, equals) is { } why)
                {
                    refused.Add(why);
                    break;
                }
            }
        }

        return refused;
    }

    /// <summary>
    /// A Wait on a field tells its author that the field changed, and when. So every type the wait can
    /// watch has to declare the field as one the saver may read, or the save is refused with the one
    /// answer the step gives at run time. A type that does not declare it gets the same answer as one
    /// that hides it, so the save does not tell which hidden field names exist on which type. A step that
    /// names no type and a workflow that fires on none is refused with <see cref="EntryFieldWaitTrigger.NeedsAType"/>.
    /// A placeholder in ContentType is refused by <see cref="Needs"/>, as for any Wait on another entry. A
    /// name that is not a type yet is not judged here, as a Request's granted fields are not: the run
    /// judges the field as the saver too, so a type made later cannot open what the save did not.
    /// </summary>
    private static async Task<List<string>> WaitFieldsMissingAsync(
        IDocumentSession session, barakoCMS.Core.Interfaces.ISensitivityService? sensitivity, ClaimsPrincipal principal, User? user,
        List<(List<string> Types, string Field, string? Literal)> waits, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var (types, field, _) in waits)
        {
            if (types.Count == 0)
            {
                missing.Add(EntryFieldWaitTrigger.NeedsAType);
                continue;
            }

            foreach (var definition in await DefinitionsOfAsync(session, types, ct))
            {
                var declared = definition.Fields.FirstOrDefault(f => f is not null && string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));
                if (declared is null || user is null || !await barakoCMS.Infrastructure.Connectors.FieldReadRule.MayReadAsync(
                        user, principal, sensitivity, definition.Name, declared, null, ct))
                {
                    missing.Add(EntryFieldWaitTrigger.NotAField);
                    break;
                }
            }
        }

        return missing;
    }

    /// <summary>The definitions the names resolve to. A name that is blank, a placeholder or no type is dropped.</summary>
    private static async Task<List<ContentTypeDefinition>> DefinitionsOfAsync(IDocumentSession session, List<string> names, CancellationToken ct)
    {
        var named = new List<ContentTypeDefinition>();
        foreach (var name in names.Where(n => n.Length > 0 && !n.Contains("{{")))
        {
            if (await AccountContentTypes.ResolveAsync(session, name, ct) is { } found) named.Add(found);
        }

        return named;
    }

    /// <summary>
    /// With no TargetId, UpdateField writes the entry that fired the workflow, so the user needs
    /// update on each type the workflow triggers on. With a TargetId the type of the target cannot
    /// be known at save time, so the action has to name it in ContentType (the run refuses a target
    /// of another type) and the user needs update on that.
    /// </summary>
    private static IEnumerable<(string Type, string Action, string Label)> UpdateNeeds(
        WorkflowDefinition workflow, WorkflowAction action, string named)
    {
        if (string.IsNullOrWhiteSpace(action.Parameters.GetValueOrDefault("TargetId")))
        {
            var triggers = workflow.TriggerContentTypes.Append(workflow.TriggerContentType)
                .Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (triggers.Count == 0) triggers.Add("");
            foreach (var trigger in triggers)
                yield return (trigger, "update", $"You cannot update '{trigger}' entries, so you cannot save a workflow that does.");
            yield break;
        }

        yield return (named, "update", string.IsNullOrWhiteSpace(named)
            ? "An UpdateField action with a TargetId must name the ContentType it updates."
            : $"You cannot update '{named}' entries, so you cannot save a workflow that does.");
    }

    /// <summary>Every action a workflow runs: those nested in a Conditional, and each compensation, included.</summary>
    internal static IEnumerable<WorkflowAction> Flatten(WorkflowDefinition workflow)
    {
        foreach (var action in workflow.Actions)
        {
            foreach (var each in Expand(action)) yield return each;
            if (action.Compensate is { } undo)
                yield return new WorkflowAction { Type = undo.Type, Parameters = undo.Parameters };
        }
    }

    internal static IEnumerable<WorkflowAction> Expand(WorkflowAction action)
    {
        yield return action;
        if (!BranchParameters.Carries(action.Type)) yield break;

        foreach (var (name, json) in action.Parameters)
        {
            if (!BranchParameters.IsWalked(action.Type, name) || string.IsNullOrWhiteSpace(json)) continue;
            foreach (var child in Children(json))
                foreach (var each in Expand(child)) yield return each;
        }
    }

    private static List<WorkflowAction> Children(string json)
    {
        var found = new List<WorkflowAction>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return found;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;
                var child = new WorkflowAction();
                foreach (var property in element.EnumerateObject())
                {
                    if (string.Equals(property.Name, "Type", StringComparison.OrdinalIgnoreCase))
                        child.Type = property.Value.GetString() ?? "";
                    else if (string.Equals(property.Name, "Parameters", StringComparison.OrdinalIgnoreCase)
                             && property.Value.ValueKind == JsonValueKind.Object)
                        foreach (var p in property.Value.EnumerateObject())
                            child.Parameters[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.GetRawText();
                }

                found.Add(child);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Not readable, so the branch never runs and there is nothing to ask for. A name or text
            // holding half of a surrogate pair parses, and throws InvalidOperationException when read.
        }

        return found;
    }
}
