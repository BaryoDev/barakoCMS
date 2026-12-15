using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Queries;

/// <summary>
/// What a save of a saved query holds a body to, shared by <c>POST /api/queries</c> and the <c>queries</c>
/// config section, so a document cannot store a query the route would refuse.
/// </summary>
internal static class QuerySave
{
    private static string? ShapeRefusal(SaveQueryRequest req)
    {
        if (req.Measures is { Count: > 0 })
        {
            if (req.Fields is { Count: > 0 }) return "An aggregate query returns figures, not fields. Remove fields.";
            if (!string.IsNullOrWhiteSpace(req.SortField)) return "An aggregate query is ordered by its groups. Remove the sort field.";
            if (req.Limit != QueryDefinition.DefaultLimit) return "An aggregate query is capped by its groups, not a limit. Remove the limit.";
            if (req.Without is not null) return "A without clause applies to a query that returns rows. Remove it or the measures.";
            return null;
        }

        if (req.Range is not null) return "A range only applies to an aggregate query. Add a measure or remove the range.";
        if (req.GroupBy is { Count: > 0 }) return "Grouping only applies to an aggregate query. Add a measure or remove the grouping.";
        return null;
    }

    private static string? ListRefusal(SaveQueryRequest req)
    {
        if (req.Filters is null || req.Filters.Any(f => f is null)) return "Filters must be a list of filters, empty if there are none.";
        if (req.Fields is not null && req.Fields.Any(f => string.IsNullOrWhiteSpace(f))) return "Every field needs a name.";
        if (req.Measures is not null && req.Measures.Any(m => m is null)) return "Every measure needs a function and a name.";
        if (req.GroupBy is not null && req.GroupBy.Any(g => g is null)) return "Every group needs a field.";
        if (req.Without is { Filters: null } || req.Without?.Filters.Any(f => f is null) == true) return "The filters of a without clause must be a list of filters, empty if there are none.";

        return QueryText.TermRefusal(req.Fields?.Count ?? 0, req.Filters.Count, req.Measures?.Count ?? 0);
    }

    /// <summary>Fills the members from the text, or says why it cannot be read or why it was given with them.</summary>
    private static string? ReadText(SaveQueryRequest req)
    {
        if (req.Text is null) return null;

        if (!string.IsNullOrWhiteSpace(req.ContentType) || req.Filters is { Count: > 0 } || req.Fields is { Count: > 0 }
            || !string.IsNullOrWhiteSpace(req.SortField) || req.Range is not null || req.GroupBy is { Count: > 0 }
            || req.Measures is { Count: > 0 } || req.Without is not null || req.Limit != QueryDefinition.DefaultLimit || req.Descending)
        {
            return "Give the query as text or as its parts, not both. A limit and a descending order are written in the text.";
        }

        var read = QueryText.Parse(req.Text);
        if (read.Definition is not { } parsed) return read.Error;

        req.ContentType = parsed.ContentType;
        req.Filters = parsed.Filters;
        req.SortField = parsed.SortField;
        req.Descending = parsed.Descending;
        req.Limit = parsed.Limit;
        req.Fields = parsed.Fields;
        req.Range = parsed.Range;
        req.GroupBy = parsed.GroupBy;
        req.Measures = parsed.Measures;
        req.Without = parsed.Without;
        return null;
    }

    /// <summary>
    /// Why the body is refused before anything is read from the database, or null, in the order the route says it. A body
    /// that is given as text has its parts filled in from the text.
    /// </summary>
    public static string? BodyRefusal(SaveQueryRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Name)) return "Name is required.";

        var textRefusal = ReadText(req);
        if (textRefusal is not null) return textRefusal;
        if (!Slugs.IsValid(req.Slug)) return "Slug must be lowercase letters, digits and hyphens.";

        var shapeRefusal = ShapeRefusal(req);
        if (shapeRefusal is not null) return shapeRefusal;

        // Nulls and sizes are answered here, before anything reads the lists. A body can say
        // "filters": null or put a null in a list, and a query may not carry more terms than the
        // text form allows.
        return ListRefusal(req);
    }

    public static void CopyFrom(QueryDefinition definition, SaveQueryRequest req)
    {
        definition.Name = req.Name.Trim();
        definition.ContentType = req.ContentType.Trim();
        definition.Filters = req.Filters;
        definition.SortField = req.SortField;
        definition.Descending = req.Descending;
        definition.Limit = req.Limit;
        definition.Fields = req.Fields ?? [];
        definition.Range = req.Range;
        definition.GroupBy = req.GroupBy;
        definition.Measures = req.Measures;
        definition.Without = req.Without;
        definition.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Why the query cannot be stored, or null. It is validated against the schema before it is
    /// stored, so an unknown or non-Public field is a 400 while the operator is still looking at the
    /// form, rather than a workflow that fails later with a message about a field they thought they
    /// had. An aggregate is checked against what this caller may read, since its figures are
    /// computed under the reader's rules, and returns no rows for a projection to name.
    /// </summary>
    public static async Task<string?> RefusalAsync(
        IDocumentSession session, IQueryRunner runner, IContextQueryRunner contextRunner, IPermissionResolver permissions,
        ISensitivityService sensitivity, QueryDefinition definition, ClaimsPrincipal user, CancellationToken ct) =>
        definition.IsAggregate
            ? (await new Run.AggregateQuery(session, permissions, sensitivity)
                .RunAsync(definition, user, null, null, execute: false, ct)).Refusal
            : await QueryForms.NeedsAContextAsync(session, definition, ct)
                // Judged for whoever saves it, the same way a step reads, so a query that names a
                // field its author may not read is refused here and not at the first run.
                ? await contextRunner.ValidateAsync(
                    definition, new QueryRunContext(null) { AsActor = true, Actor = QueryForms.UserIdOf(user) }, ct)
                : await runner.ValidateAsync(definition, ct);

    public static Task RecordAsync(
        IDocumentSession session, string tenantSlug, QueryDefinition definition, bool created, ClaimsPrincipal user, CancellationToken ct)
    {
        var actorId = ActingCaller.IdOf(user);
        var metadata = new Dictionary<string, object>
        {
            ["slug"] = definition.Slug,
            ["contentType"] = definition.ContentType,
            // What leaves, which is the part a review asks about.
            ["fields"] = string.Join(", ", definition.Fields),
            ["limit"] = definition.Limit,
        };

        // The other type a without clause looks at: names only, never a filter value.
        if (definition.Without is { } without)
        {
            metadata["without"] = $"{without.ContentType}.{without.Field}";
        }

        return AuditLog.RecordAsync(session, tenantSlug,
            created ? "query.created" : "query.updated",
            actorId, user.FindFirst("Username")?.Value,
            targetType: nameof(QueryDefinition), targetId: definition.Id.ToString(),
            metadata: metadata, ct: ct);
    }

    /// <summary>The audit entry of a delete, as the delete route writes it.</summary>
    public static Task RecordDeletedAsync(
        IDocumentSession session, string tenantSlug, QueryDefinition definition, ClaimsPrincipal user, CancellationToken ct) =>
        AuditLog.RecordAsync(session, tenantSlug, "query.deleted", ActingCaller.IdOf(user),
            user.FindFirst("Username")?.Value,
            targetType: nameof(QueryDefinition), targetId: definition.Id.ToString(),
            metadata: new Dictionary<string, object> { ["slug"] = definition.Slug }, ct: ct);
}
