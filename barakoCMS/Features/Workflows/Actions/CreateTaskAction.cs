using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Attributes;
using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action plugin for creating new content items.
/// Useful for auto-generating tasks, tickets, or related content based on triggers.
/// </summary>
/// <remarks>
/// Retry safe. The new entry's id comes from the attempt's <c>IdempotencyKey</c>, which is the same
/// on every rerun of one attempt. The run's own attempt record is committed apart from this
/// action's write, so a rerun after the write but before the record finds the entry under that id
/// and reports success again instead of creating a second one, or failing on a uniqueness rule the
/// first try's entry now holds. An entry under that id that this step did not make is a permanent
/// failure: the task is marked with the run's id in <c>SourceRunId</c>, as CreateContent marks its
/// entries, and a rerun takes the entry as its own only when the type and that run id match. A call
/// with no key, as a direct call is, gets a new id each time. A task that was erased is not found, so
/// a rerun or a manual retry after the erasure makes it again under the same id.
/// </remarks>
[WorkflowActionMetadata(
    Description = "Create new content items automatically (tasks, tickets, etc.)",
    Group = WorkflowActionGroup.Content,
    RequiredParameters = new[] { "ContentType", "Title" },
    OptionalParameters = new[] { "Status" },
    ExampleJson = @"{""Type"":""CreateTask"",""Parameters"":{""ContentType"":""Task"",""Title"":""Review {{contentType}}"",""Status"":""Draft""}}"
)]
internal class CreateTaskAction : IWorkflowAction
{
    private readonly IDocumentSession _session;
    private readonly ILogger<CreateTaskAction> _logger;
    private readonly IContentWriter _contentWriter;
    private readonly Microsoft.Extensions.Configuration.IConfiguration? _configuration;
    private readonly IServiceProvider? _services;

    /// <summary>The keys the action adds itself, which a user's create rule is not asked about.</summary>
    private static readonly HashSet<string> ServerKeys = new(StringComparer.OrdinalIgnoreCase) { "SourceContentId", "SourceContentType" };

    /// <summary>
    /// Creates a new CreateTaskAction.
    /// </summary>
    public CreateTaskAction(IDocumentSession session, ILogger<CreateTaskAction> logger, IContentWriter contentWriter,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
        IServiceProvider? services = null)
    {
        _services = services;
        _configuration = configuration;
        _contentWriter = contentWriter;
        _session = session;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Type => "CreateTask";

    /// <inheritdoc />
    public bool HonoursIdempotencyKey => true;

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        RunAsync(parameters, content, null, ct);

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        RunAsync(context.Parameters, context.Content, context.RunAs, ct);

    private async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, Guid? runAs, CancellationToken ct)
    {
        var contentType = parameters.GetValueOrDefault("ContentType", "Task");
        var contentId = ResolveId(parameters);
        var runId = Guid.TryParse(parameters.GetValueOrDefault("RunId"), out var parsedRun) ? parsedRun : (Guid?)null;

        if (await RerunOutcomeAsync(contentId, contentType, runId, parameters, ct) is { } rerun)
            return rerun;

        var copied = parameters.Keys.Where(k => k.StartsWith("Data.")).Select(k => k.Substring(5)).ToList();

        var (definition, typeRefusal) = await ReadTypeAsync(contentType, copied, ct);
        if (typeRefusal is not null)
            return WorkflowActionResult.PermanentFailure(typeRefusal);

        var status = parameters.GetValueOrDefault("Status", "Draft");
        var title = parameters.GetValueOrDefault("Title", $"Auto-generated from {content.ContentType}");
        var data = new Dictionary<string, object>
        {
            { "Title", title },
            { "SourceContentId", content.Id.ToString() },
            { "SourceContentType", content.ContentType }
        };

        // Copy additional fields from parameters
        foreach (var param in parameters.Where(p => p.Key.StartsWith("Data.")))
        {
            var fieldName = param.Key.Substring(5); // Remove "Data." prefix
            data[fieldName] = param.Value;
        }

        var refusal = ReadJsonFields(parameters, definition, copied, data);
        if (refusal is not null)
            return WorkflowActionResult.PermanentFailure(refusal);

        // A run that acts as a user sets only what that user may set, as a request to create the entry
        // asks. The two keys the action adds to say where the task came from are not the user's, unless
        // a Data parameter names one: then the step chose its value and it is asked like any other.
        var own = ServerKeys.Where(k => !copied.Contains(k, StringComparer.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (runAs is { } user
            && await ScheduledRunIdentity.CreateRefusalAsync(_services, contentType, data, own, user, ct) is { } denied)
            return WorkflowActionResult.PermanentFailure(denied);

        var created = new barakoCMS.Events.ContentCreated(
            contentId,
            contentType,
            data,
            Enum.TryParse<barakoCMS.Models.ContentStatus>(status, out var parsedStatus)
                ? parsedStatus
                : barakoCMS.Models.ContentStatus.Draft,
            runAs ?? content.LastModifiedBy,
            null,
            barakoCMS.Models.SensitivityLevel.Public, DateTime.UtcNow);

        return await WriteAsync(created, contentType, content.Id, runId, ct);
    }

    /// <summary>Writes the task and commits it. A uniqueness refusal is permanent; a collision on the id means another node ran this attempt.</summary>
    private async Task<WorkflowActionResult> WriteAsync(
        barakoCMS.Events.ContentCreated created, string contentType, Guid sourceId, Guid? runId, CancellationToken ct)
    {
        barakoCMS.Models.Content newContent;
        try
        {
            newContent = await _contentWriter.CreateAsync(created, ct);
        }
        catch (ContentUniquenessException refused) when (!refused.IsInProgress)
        {
            // Nothing was staged. The same values are refused the same way on a retry, and the text
            // names the rule and the type and nothing else, so it is safe on the run.
            return WorkflowActionResult.PermanentFailure($"The {contentType} entry was refused: {refused.Message}");
        }

        // On the document, as CreateContent does: ContentCreated is public API and has no place for it.
        if (runId is { } run)
        {
            newContent.SourceRunId = run;
            _session.Store(newContent);
        }

        try
        {
            await _session.SaveChangesAsync(ct);
        }
        catch (Marten.Exceptions.ExistingStreamIdCollisionException)
        {
            // Another node may have run this attempt first, in which case the next try finds its entry
            // and reports it. A stream with no document holds the id the same way, and then it fails again.
            return WorkflowActionResult.Failure("An entry or event stream with that id already exists.");
        }

        _logger.LogInformation(
            "Created new {ContentType} with ID {ContentId} from workflow trigger on {SourceId}",
            contentType, newContent.Id, sourceId);

        return WorkflowActionResult.Success();
    }

    private static Guid ResolveId(Dictionary<string, string> parameters) =>
        parameters.TryGetValue("IdempotencyKey", out var key) && !string.IsNullOrWhiteSpace(key)
            ? DeterministicId.From(key)
            : Guid.NewGuid();

    /// <summary>
    /// The outcome of a rerun of an attempt whose entry is already written under its id, or null when
    /// there is no such entry and the step goes on to create it. Done only when the entry is a task of
    /// this type that an earlier try of this step made in this run. An entry that is not is a permanent failure,
    /// and is not reported as a task that was created.
    /// </summary>
    private async Task<WorkflowActionResult?> RerunOutcomeAsync(
        Guid contentId, string contentType, Guid? runId, Dictionary<string, string> parameters, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(parameters.GetValueOrDefault("IdempotencyKey"))
            || await _session.LoadAsync<barakoCMS.Models.Content>(contentId, ct) is not { } existing)
            return null;

        return barakoCMS.Core.ContentTypeName.Same(existing.ContentType, contentType) && existing.SourceRunId == runId
            ? WorkflowActionResult.Success()
            : WorkflowActionResult.PermanentFailure("An entry with that id exists and was not made by this action.");
    }

    /// <summary>
    /// Reads the type this action writes and returns the refusal, or null. This action writes without
    /// the validator, so it reads the type with the validator's lookup: a type the account owns counts
    /// as defined, and its fields are the ones checked here and in <see cref="ReadJsonFields"/>. The
    /// type is read only when the rule is on or a field is copied.
    /// </summary>
    private async Task<(barakoCMS.Models.ContentTypeDefinition? Definition, string? Refusal)> ReadTypeAsync(
        string contentType, List<string> copied, CancellationToken ct)
    {
        var requireDefined = barakoCMS.Core.Validation.RequiredContentType.IsOn(_configuration);
        if (!requireDefined && copied.Count == 0)
            return (null, null);

        barakoCMS.Models.ContentTypeDefinition? definition;
        try
        {
            definition = await barakoCMS.Infrastructure.Services.AccountContentTypes.ResolveAsync(_session, contentType, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException)
        {
            // A retry finds the same two spellings, so this fails once rather than five times.
            return (null, barakoCMS.Core.Validation.RequiredContentType.Ambiguous(contentType));
        }

        if (requireDefined && definition is null)
            return (null, barakoCMS.Core.Validation.RequiredContentType.Refusal(contentType));

        // A parameter is text and an inline image is an object checked byte by byte, so no value
        // this action can be given is one.
        var image = definition?.Fields.FirstOrDefault(f =>
            f is not null
            && barakoCMS.Core.Validation.InlineImageFields.Is(f.Type)
            && copied.Contains(f.Name, StringComparer.OrdinalIgnoreCase));
        if (image is not null)
            return (definition, $"Field '{image.Name}' holds an inline image, which this action cannot set.");

        return (definition, null);
    }

    /// <summary>
    /// A copied json field takes only a whole list or object from one placeholder, read from its
    /// JSON text. Returns the refusal, which does not name the value, or null.
    /// </summary>
    private static string? ReadJsonFields(
        Dictionary<string, string> parameters, barakoCMS.Models.ContentTypeDefinition? definition, List<string> copied,
        Dictionary<string, object> data)
    {
        if (copied.Count == 0)
            return null;

        var declared = definition?.Fields;
        var sent = copied.Where(data.ContainsKey).ToDictionary(k => k, k => data[k]);
        var refusal = barakoCMS.Core.Validation.JsonTextFields.Read(
            declared, sent, key => ActionParameters.IsStructured(parameters, "Data." + key));
        if (refusal is not null)
            return refusal;

        foreach (var (key, value) in sent)
            data[key] = value;
        return null;
    }
}
