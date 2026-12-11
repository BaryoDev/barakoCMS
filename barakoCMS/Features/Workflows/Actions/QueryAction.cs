using System.Globalization;
using System.Text.Json;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Reads entries with a saved query and hands the first row's fields to the steps after it.
/// </summary>
/// <remarks>
/// <c>{ "Type": "Query", "Parameters": { "Query": "student-by-number" }, "Capture": ["Email"] }</c>,
/// then a later step reads <c>{{actions.0.Email}}</c>. The query is the saved one, so what it reads
/// is reviewed where queries are written and not in each workflow.
///
/// The query's parameters are bound as values from the entry that fired the run
/// (<c>@id</c>, <c>@createdAt</c>, <c>@data.Field</c>) and from earlier steps
/// (<c>@actions.N.name</c>). Nothing in an entry is read as query text. The slug is not resolved
/// against the entry either, so entry data cannot choose which query runs.
///
/// Every read is made as the user behind the event that fired the run, the same way references are
/// followed, and goes through the permission and sensitivity services a read of one entry uses. With
/// nobody behind the event only Public fields are read. A field the user may not read fails the step
/// with a message, and is never dropped.
///
/// The attempt records how many rows the query returned, never a value and no entry id. Values,
/// and an id if the query selects <c>id</c>, are kept only as an output the workflow captured,
/// which is how every output is kept.
/// </remarks>
[barakoCMS.Infrastructure.Attributes.WorkflowActionMetadata(
    Description = "Read entries with a saved query and pass the first row's fields to later steps",
    Group = barakoCMS.Infrastructure.Attributes.WorkflowActionGroup.Data,
    RequiredParameters = new[] { "Query" },
    SelfResolvedParameters = new[] { "Query" },
    ExampleJson = @"{""Type"":""Query"",""Parameters"":{""Query"":""student-by-number""},""Capture"":[""Email"",""Name""]}"
)]
internal sealed class QueryAction(
    IQuerySession session,
    IContextQueryRunner runner,
    ITemplateVariableExtractor variables,
    ILogger<QueryAction> logger) : IWorkflowAction
{
    public const string SlugParameter = StepQueryRunner.SlugParameter;

    private readonly StepQueryRunner _reads = new(session, runner, variables, logger);

    public string Type => "Query";

    public bool SafeInConfigTest => true;

    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        Task.FromResult(WorkflowActionResult.PermanentFailure("A Query step runs with its context, so it reads as the user behind the run."));

    public async Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct)
    {
        var ran = await _reads.RunAsync(context, shape: null, ct);
        return ran.Failure ?? OutputsFrom(ran.Slug!, ran.Definition!, ran.Result!);
    }

    /// <summary>The first row's selected fields as the step's outputs, or the failure when a name or a value cannot be handed on.</summary>
    private static WorkflowActionResult OutputsFrom(string slug, QueryDefinition definition, QueryResult result)
    {
        var names = new List<string>();
        foreach (var field in definition.Fields)
        {
            var name = field.Replace('.', '_');
            if (!ActionOutputs.IsValidName(name))
            {
                return WorkflowActionResult.PermanentFailure($"Query '{slug}' selects '{field}', which cannot be an output name.");
            }

            if (names.Contains(name, StringComparer.Ordinal))
            {
                return WorkflowActionResult.PermanentFailure($"Query '{slug}' selects two fields that would both be the output '{name}'.");
            }

            names.Add(name);
        }

        if (names.Count > ActionOutputs.MaxCaptured)
        {
            return WorkflowActionResult.PermanentFailure(
                $"Query '{slug}' selects {names.Count} fields, and a step may hand on at most {ActionOutputs.MaxCaptured}.");
        }

        var first = result.Rows.Count > 0 ? result.Rows[0] : null;
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < names.Count; i++)
        {
            var text = first is not null && first.TryGetValue(definition.Fields[i], out var value) ? QueryBinding.Text(value) : string.Empty;
            if (text.Length > ActionOutputs.MaxValueLength)
            {
                // Failed and not cut: a value that is not the whole value would go on into a message.
                return WorkflowActionResult.PermanentFailure(
                    $"Query '{slug}': the value of '{definition.Fields[i]}' is longer than the {ActionOutputs.MaxValueLength} characters a step may hand on.");
            }

            outputs[names[i]] = text;
        }

        return WorkflowActionResult.Success(outputs) with { Note = Note(slug, result) };
    }

    /// <summary>What the record says about the rows: how many came back. Never a value, and no id.</summary>
    /// <remarks>
    /// The count is the rows the query returned, so a limit caps it. The ids are not listed: the
    /// runner stores an attempt's error through the credential redaction, which takes out anything
    /// shaped like a GUID, and a run viewer may not read the type the entries belong to.
    /// </remarks>
    internal static string Note(string slug, QueryResult result)
    {
        if (result.Count == 0) return $"Query '{slug}' returned no entries, so its outputs are empty.";

        return $"Query '{slug}' returned {result.Count} {(result.Count == 1 ? "entry" : "entries")}."
            + (result.Count > 1 ? " The first row was kept." : string.Empty);
    }
}
