using barakoCMS.Core.Interfaces;
using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// What the steps that make a task entry share: the id an attempt's key gives it, the check for an
/// entry an earlier try already made, the type rule and the write.
/// </summary>
/// <remarks>
/// Used by CreateTask and by Decision, so the two cannot come to disagree about what a rerun of one
/// attempt does after a crash between the write and the record of it.
/// </remarks>
internal static class TaskEntries
{
    /// <summary>The id the attempt's key gives the entry, or a new one for a call with no key.</summary>
    public static Guid IdFor(Dictionary<string, string> parameters) =>
        parameters.TryGetValue("IdempotencyKey", out var key) && !string.IsNullOrWhiteSpace(key)
            ? DeterministicId.From(key)
            : Guid.NewGuid();

    /// <summary>An entry under the id that an earlier try of this step made, and what to make of it.</summary>
    internal enum Found
    {
        /// <summary>No entry is stored under the id, or the call has no key.</summary>
        None,

        /// <summary>A task of this type that this run made.</summary>
        Own,

        /// <summary>An entry this step did not make.</summary>
        Foreign,
    }

    /// <summary>
    /// The entry an earlier try of this attempt wrote under its id. Own only when it is a task of this
    /// type that this run made: the type and the run id on the document have to match.
    /// </summary>
    public static async Task<(Found Kind, barakoCMS.Models.Content? Entry)> FindAsync(
        IDocumentSession session, Guid contentId, string contentType, Guid? runId, Dictionary<string, string> parameters, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(parameters.GetValueOrDefault("IdempotencyKey"))
            || await session.LoadAsync<barakoCMS.Models.Content>(contentId, ct) is not { } existing)
            return (Found.None, null);

        return barakoCMS.Core.ContentTypeName.Same(existing.ContentType, contentType) && existing.SourceRunId == runId
            ? (Found.Own, existing)
            : (Found.Foreign, null);
    }

    /// <summary>The refusal for an entry under the id that this step did not make.</summary>
    public static WorkflowActionResult NotOurs() =>
        WorkflowActionResult.PermanentFailure("An entry with that id exists and was not made by this action.");

    /// <summary>
    /// Reads the type a step writes and returns the refusal, or null. A step that writes without the
    /// validator reads the type with the validator's lookup: a type the account owns counts as defined.
    /// The type is read only when the rule is on or a field is copied.
    /// </summary>
    public static async Task<(barakoCMS.Models.ContentTypeDefinition? Definition, string? Refusal)> ReadTypeAsync(
        IDocumentSession session, Microsoft.Extensions.Configuration.IConfiguration? configuration,
        string contentType, List<string> copied, CancellationToken ct)
    {
        var requireDefined = barakoCMS.Core.Validation.RequiredContentType.IsOn(configuration);
        if (!requireDefined && copied.Count == 0)
            return (null, null);

        barakoCMS.Models.ContentTypeDefinition? definition;
        try
        {
            definition = await barakoCMS.Infrastructure.Services.AccountContentTypes.ResolveAsync(session, contentType, ct);
        }
        catch (barakoCMS.Core.AmbiguousContentTypeException)
        {
            // A retry finds the same two spellings, so this fails once rather than five times.
            return (null, barakoCMS.Core.Validation.RequiredContentType.Ambiguous(contentType));
        }

        if (requireDefined && definition is null)
            return (null, barakoCMS.Core.Validation.RequiredContentType.Refusal(contentType));

        // A parameter is text and an inline image is an object checked byte by byte, so no value
        // a step can be given is one.
        var image = definition?.Fields.FirstOrDefault(f =>
            f is not null
            && barakoCMS.Core.Validation.InlineImageFields.Is(f.Type)
            && copied.Contains(f.Name, StringComparer.OrdinalIgnoreCase));
        if (image is not null)
            return (definition, $"Field '{image.Name}' holds an inline image, which this action cannot set.");

        return (definition, null);
    }

    /// <summary>Writes the task and commits it. A uniqueness refusal is permanent; a collision on the id means another node ran this attempt.</summary>
    public static async Task<WorkflowActionResult> WriteAsync(
        IContentWriter contentWriter, IDocumentSession session, ILogger logger,
        barakoCMS.Events.ContentCreated created, string contentType, Guid sourceId, Guid? runId, CancellationToken ct)
    {
        barakoCMS.Models.Content newContent;
        try
        {
            newContent = await contentWriter.CreateAsync(created, ct);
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
            session.Store(newContent);
        }

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Marten.Exceptions.ExistingStreamIdCollisionException)
        {
            // Another node may have run this attempt first, in which case the next try finds its entry
            // and reports it. A stream with no document holds the id the same way, and then it fails again.
            return WorkflowActionResult.Failure("An entry or event stream with that id already exists.");
        }

        logger.LogInformation(
            "Created new {ContentType} with ID {ContentId} from workflow trigger on {SourceId}",
            contentType, newContent.Id, sourceId);

        return WorkflowActionResult.Success();
    }
}
