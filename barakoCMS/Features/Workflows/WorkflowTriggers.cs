using System.Linq.Expressions;
using barakoCMS.Models;

namespace barakoCMS.Features.Workflows;

/// <summary>Which content types and events a workflow fires for, and the query that finds the workflows for an event.</summary>
/// <remarks>
/// Shared by the run queue, the validator and the response, for the reason
/// <see cref="WorkflowConditions"/> is shared: two readings of the same fields would disagree the
/// first time one of them changed.
/// </remarks>
internal static class WorkflowTriggers
{
    /// <summary>
    /// <see cref="WorkflowDefinition.TriggerContentType"/> followed by every entry in
    /// <see cref="WorkflowDefinition.TriggerContentTypes"/>, blanks dropped and each type once.
    /// </summary>
    /// <remarks>
    /// A document saved before the list existed deserialises with an empty list, so this is its
    /// single type and nothing else. No upcaster is needed for that.
    /// </remarks>
    internal static List<string> ContentTypes(WorkflowDefinition workflow) =>
        Merge(workflow.TriggerContentType, workflow.TriggerContentTypes);

    /// <summary>
    /// <see cref="WorkflowDefinition.TriggerEvent"/> followed by every entry in
    /// <see cref="WorkflowDefinition.TriggerEvents"/>, blanks dropped and each event once.
    /// </summary>
    internal static List<string> Events(WorkflowDefinition workflow) =>
        Merge(workflow.TriggerEvent, workflow.TriggerEvents);

    /// <summary>The workflows that listen for <paramref name="eventType"/>, whatever the content type.</summary>
    /// <remarks>
    /// Checks the single field as well as the list, because a stored document written before a
    /// list existed has no list, and a document stored straight through a session need not fill it.
    ///
    /// The content type is not in the filter: a stored trigger and the type an event carries can
    /// differ in case ("Order" and "order"), and a case-insensitive match on a list inside the
    /// document does not translate to SQL. <see cref="SwitchedOn"/> finishes the match.
    /// </remarks>
    internal static Expression<Func<WorkflowDefinition, bool>> FiredBy(string eventType) =>
        w => w.TriggerEvent == eventType || w.TriggerEvents.Contains(eventType);

    /// <summary>
    /// The workflows among <paramref name="fired"/> that are switched on and list
    /// <paramref name="contentType"/>, ignoring case.
    /// </summary>
    /// <remarks>
    /// Applied to what the query returned and not written into <see cref="FiredBy"/>. A definition
    /// stored before the flag existed has no such field, and in SQL a comparison with a missing
    /// field is null, which a filter reads the same as off. Read into the class, a missing field
    /// keeps the default, which is on.
    ///
    /// A workflow comes back once however many of its types match. A blank type matches nothing.
    /// </remarks>
    internal static List<WorkflowDefinition> SwitchedOn(IEnumerable<WorkflowDefinition> fired, string contentType) =>
        fired.Where(workflow => workflow.Enabled && !workflow.Imported
                && ContentTypes(workflow).Any(type => barakoCMS.Core.ContentTypeName.Same(type, contentType)))
            .ToList();

    /// <summary>
    /// Stores the trigger in the shape every reader understands: each list holds every value, and
    /// each single field holds the first.
    /// </summary>
    internal static void Normalise(WorkflowDefinition workflow)
    {
        var types = ContentTypes(workflow);
        workflow.TriggerContentTypes = types;
        workflow.TriggerContentType = types.Count > 0 ? types[0] : string.Empty;

        var events = Events(workflow);
        workflow.TriggerEvents = events;
        workflow.TriggerEvent = events.Count > 0 ? events[0] : string.Empty;

        // A stored definition and the API always carry the policy the run will use: what the action
        // says, and for one that says nothing Halt for a Wait and Continue for the rest. The runner
        // still reads it through the same rule for a definition stored without one.
        foreach (var action in workflow.Actions ?? [])
        {
            if (action is not null) action.OnFailure = Actions.WaitAction.PolicyOf(action);
        }
    }

    private static List<string> Merge(string? single, List<string>? listed)
    {
        var values = new List<string>();

        if (!string.IsNullOrWhiteSpace(single))
        {
            values.Add(single);
        }

        foreach (var value in listed ?? [])
        {
            if (!string.IsNullOrWhiteSpace(value) && !values.Contains(value, StringComparer.Ordinal))
            {
                values.Add(value);
            }
        }

        return values;
    }
}
