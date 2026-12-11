using System.Security.Claims;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Creates an entry through the same checks as <c>POST /api/contents</c>: field sensitivity, the
/// type's validation and its lifecycle hooks. An entry the checks refuse fails the step and
/// nothing is written.
/// </summary>
/// <remarks>
/// A write a uniqueness rule of the type refuses fails the step for good, with the rule's own
/// message, since the same values are refused the same way on a retry. A refusal because another
/// write of the same values has not finished is the one that may pass later, so it is not caught
/// here and the step is retried. <c>SkipIfExists</c> set to <c>true</c> counts a refusal by a
/// uniqueness rule as done instead: the step succeeds with <c>skipped</c> <c>true</c> and writes
/// nothing, as a Transition of an entry already in the end state does. The refusal does not say
/// which entry holds the values, since the reader may have no right to see it, so no id is
/// returned. It covers nothing else: a missing field or a failed check still fails the step. A type
/// with a field change running refuses every write until the change completes, which the checks and
/// the writer both report as busy: that fails the step but is retried, since a later try passes.
/// </remarks>
[WorkflowActionMetadata(
    Description = "Create an entry of a content type, validated like any other write",
    Group = WorkflowActionGroup.Content,
    RequiredParameters = new[] { "ContentType" },
    OptionalParameters = new[] { "Status", "Data.<field>", "SkipIfExists" },
    ExampleJson = @"{""Type"":""CreateEntry"",""Parameters"":{""ContentType"":""task"",""Status"":""Draft"",""Data.Title"":""Review {{data.Title}}""}}"
)]
internal partial class CreateEntryAction(
    IDocumentSession session,
    IContentCreator creator,
    ILogger<CreateEntryAction> logger) : IWorkflowAction
{
    /// <inheritdoc />
    public string Type => "CreateEntry";

    public bool HonoursIdempotencyKey => true;

    public bool SafeInConfigTest => true;

    /// <summary>The parameter that counts an entry a uniqueness rule refuses as done.</summary>
    public const string SkipIfExistsParameter = "SkipIfExists";

    /// <summary>Whether the text is one a <see cref="SkipIfExistsParameter"/> may hold, as saved: blank, true, false (any case), or a value that is wholly one placeholder, read at the run.</summary>
    public static bool IsSkipIfExistsValue(string? text) =>
        string.IsNullOrWhiteSpace(text)
        || bool.TryParse(text.Trim(), out _)
        || WholePlaceholder().IsMatch(text.Trim());

    [System.Text.RegularExpressions.GeneratedRegex(@"^\{\{[^{}]+\}\}\z", System.Text.RegularExpressions.RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial System.Text.RegularExpressions.Regex WholePlaceholder();

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        RunAsync(parameters, content, null, ct);

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        RunAsync(context.Parameters, context.Content, context.RunAs, ct);

    private async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, Guid? runAs, CancellationToken ct)
    {
        var contentType = parameters.GetValueOrDefault("ContentType");
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return WorkflowActionResult.PermanentFailure("CreateEntry needs a ContentType.");
        }

        var status = ContentStatus.Draft;
        if (parameters.GetValueOrDefault("Status") is { Length: > 0 } named
            && !Enum.TryParse(named, ignoreCase: true, out status))
        {
            return WorkflowActionResult.PermanentFailure($"'{named}' is not a content status.");
        }

        var skipText = parameters.GetValueOrDefault(SkipIfExistsParameter);
        if (!string.IsNullOrWhiteSpace(skipText) && !bool.TryParse(skipText.Trim(), out _))
        {
            return WorkflowActionResult.PermanentFailure($"{SkipIfExistsParameter} must be true or false.");
        }

        var skipIfExists = bool.TryParse(skipText?.Trim(), out var skip) && skip;

        var data = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var param in parameters.Where(p => p.Key.StartsWith("Data.", StringComparison.Ordinal)))
        {
            data[param.Key["Data.".Length..]] = param.Value;
        }

        // The key is stable across reruns of this one action, so a rerun after the entry committed
        // but before the outcome was recorded finds its own entry instead of creating a second.
        Guid? entryId = parameters.TryGetValue("IdempotencyKey", out var key) && !string.IsNullOrWhiteSpace(key)
            ? new Guid(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("CreateEntry:" + key))[..16])
            : null;
        if (entryId is { } known && await session.LoadAsync<barakoCMS.Models.Content>(known, ct) is not null)
        {
            return WorkflowActionResult.Success(new Dictionary<string, string> { ["Id"] = known.ToString(), ["skipped"] = "false" });
        }

        var request = new ContentCreateRequest { Id = entryId, ContentType = contentType, Data = data, Status = status };

        // The workflow holds no user's rights: an empty principal, so field sensitivity drops what
        // an anonymous caller could not set. The events record Guid.Empty, as other system writes do,
        // unless a run on the Schedule trigger acts as a user: the events then name them and the
        // sensitivity check reads that user's stored roles, so a field they may not write is refused.
        var context = new DefaultHttpContext { User = ScheduledRunIdentity.PrincipalOf(runAs) };

        var errors = await creator.CheckAsync(request, runAs ?? Guid.Empty, context, batch: null, ct);
        if (errors.Count > 0)
        {
            // A field change running on the type is the one refusal that passes later, so it is retried.
            return request.Busy
                ? WorkflowActionResult.Failure(ContentTypeBusyException.StepMessage(contentType, string.Join("; ", errors)))
                : WorkflowActionResult.PermanentFailure($"The {contentType} entry was refused: {string.Join("; ", errors)}");
        }

        return await StageAsync(request, runAs, content, skipIfExists, ct);
    }

    private async Task<WorkflowActionResult> StageAsync(
        ContentCreateRequest request, Guid? runAs, barakoCMS.Models.Content content, bool skipIfExists, CancellationToken ct)
    {
        barakoCMS.Models.Content created;
        try
        {
            created = await creator.StageAsync(request, runAs ?? Guid.Empty, batch: null, ct);
        }
        catch (barakoCMS.Core.Interfaces.ContentUniquenessException refused) when (!refused.IsInProgress)
        {
            // This action's session is not saved after a refusal, and the runner records the outcome
            // in a session of its own, so nothing staged here is committed. The same values are
            // refused the same way on a retry, so this is not retried, and the text is the one the
            // API answers 409 with.
            return skipIfExists
                ? WorkflowActionResult.Success(new Dictionary<string, string> { ["skipped"] = "true" })
                : WorkflowActionResult.PermanentFailure($"The {request.ContentType} entry was refused: {refused.Message}");
        }
        catch (ContentTypeBusyException busy)
        {
            // The writer refuses while a field change runs on the type, as the checks do, and it ends the same way.
            return WorkflowActionResult.Failure(ContentTypeBusyException.StepMessage(request.ContentType, busy.Message));
        }
        catch (ContentCreateRefusedException refused)
        {
            // Numbering refuses a number that does not fit its series, one already issued, or a branch
            // with no code. The same values are refused the same way on a retry, and SkipIfExists
            // covers a uniqueness rule only, so this is never counted as done.
            return WorkflowActionResult.PermanentFailure($"The {request.ContentType} entry was refused: {refused.Message}");
        }

        await session.SaveChangesAsync(ct);

        logger.LogInformation(
            "Created {ContentType} {ContentId} from workflow trigger on {SourceId}", request.ContentType, created.Id, content.Id);

        return WorkflowActionResult.Success(new Dictionary<string, string> { ["Id"] = created.Id.ToString(), ["skipped"] = "false" });
    }
}
