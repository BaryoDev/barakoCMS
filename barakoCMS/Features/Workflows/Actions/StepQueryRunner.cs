using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// What a step that runs a saved query shares: finding the query in the run's own tenant, binding
/// its parameters from the run, and running it as the user behind the event, or as the user a run on
/// a clock acts as.
/// </summary>
/// <remarks>
/// One place for it, so the Query step and the ForEach step read the same way. Two copies would
/// answer differently the first time a rule about who the query reads as was fixed in one of them.
/// </remarks>
internal sealed class StepQueryRunner(
    IQuerySession session,
    IContextQueryRunner runner,
    ITemplateVariableExtractor variables,
    ILogger logger,
    string step = "Query")
{
    /// <summary>The slug parameter both steps use.</summary>
    public const string SlugParameter = "Query";

    /// <summary>What a run found: the query and its rows, or the failure that ends the step.</summary>
    internal sealed record Ran(string? Slug, QueryDefinition? Definition, QueryResult? Result, WorkflowActionResult? Failure);

    /// <summary>
    /// Runs the step's saved query. <paramref name="shape"/> changes the definition after it is
    /// loaded and before it is bound, for a step that needs a different limit than the one saved.
    /// <paramref name="rowCeiling"/> lets that limit go past the most a query returns, by the one row
    /// a step reads to learn whether its result is cut.
    /// </summary>
    public async Task<Ran> RunAsync(
        WorkflowContext context, Func<QueryDefinition, QueryDefinition>? shape, CancellationToken ct, int? rowCeiling = null)
    {
        var (loaded, slug, refused) = await LoadAsync(context, ct);
        if (refused is not null) return new Ran(slug, null, null, refused);

        var definition = shape is null ? loaded! : shape(loaded!);
        var (values, problem) = QueryBinding.Bind(definition, context.Content, context.Outputs);
        if (problem is not null)
        {
            return new Ran(slug, definition, null, WorkflowActionResult.Failure($"Query '{slug}': {problem}"));
        }

        var actor = context.RunAs
            ?? (variables is IWorkflowActor source
                ? await source.ActorOfAsync(context.Content, context.TriggerEvent, context.EventSequence, ct)
                : Guid.Empty);

        QueryResult result;
        try
        {
            result = await runner.RunAsync(
                definition, new QueryRunContext(values) { AsActor = true, Actor = actor, RowCeiling = rowCeiling }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The type only. The text of an exception can carry the values the query was given.
            logger.LogWarning("{Step} step '{Slug}' failed with {Error}", step, slug, ex.GetType().Name);
            return new Ran(slug, definition, null, WorkflowActionResult.Failure($"Query '{slug}' could not be run: {ex.GetType().Name}."));
        }

        if (!result.Ok)
        {
            // A refusal is the same answer when asked again, so it is not retried. A run that took too
            // long may not be, so that one is.
            var refusal = $"Query '{slug}': {result.Refusal}";
            var failure = result.TimedOut ? WorkflowActionResult.Failure(refusal) : WorkflowActionResult.PermanentFailure(refusal);
            return new Ran(slug, definition, result, failure);
        }

        return new Ran(slug, definition, result, null);
    }

    /// <summary>The saved query the step names, or the failure that ends the step: no name, a bad name, another tenant, or no such query.</summary>
    private async Task<(QueryDefinition? Definition, string? Slug, WorkflowActionResult? Failure)> LoadAsync(
        WorkflowContext context, CancellationToken ct)
    {
        var slug = context.Parameters.GetValueOrDefault(SlugParameter);
        if (string.IsNullOrWhiteSpace(slug))
        {
            return (null, null, WorkflowActionResult.PermanentFailure("No 'Query' parameter names a saved query."));
        }

        if (!Slugs.IsValid(slug))
        {
            return (null, slug, WorkflowActionResult.PermanentFailure("The 'Query' parameter is not a saved query name. A name is lowercase letters, digits and hyphens."));
        }

        // One tenant for the whole step. The session is the run's own, so this holds unless a host
        // wired it otherwise, and then nothing is read.
        if (!string.Equals(TenantScopes.SlugFor(session.TenantId), context.TenantId, StringComparison.Ordinal))
        {
            return (null, slug, WorkflowActionResult.PermanentFailure("The query was not run, because this step was not given the tenant of its run."));
        }

        var definition = await session.Query<QueryDefinition>()
            .FirstOrDefaultAsync(q => q.Slug == slug && q.DeletedAt == null, ct);
        return definition is null
            ? (null, slug, WorkflowActionResult.PermanentFailure($"The saved query '{slug}' does not exist."))
            : (definition, slug, null);
    }
}
