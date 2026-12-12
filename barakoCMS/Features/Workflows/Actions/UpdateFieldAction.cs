using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Attributes;
using barakoCMS.Infrastructure.Services;
using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Actions;

/// <summary>
/// Workflow action plugin for updating fields on content items.
/// Supports updating the triggering content or other content by ID.
/// </summary>
[WorkflowActionMetadata(
    Description = "Update fields on content items (status, data fields, etc.)",
    Group = WorkflowActionGroup.Content,
    RequiredParameters = new[] { "Field", "Value" },
    OptionalParameters = new[] { "TargetId", "ContentType" },
    ExampleJson = @"{""Type"":""UpdateField"",""Parameters"":{""Field"":""data.Status"",""Value"":""Approved""}}"
)]
internal class UpdateFieldAction : IWorkflowAction
{
    /// <summary>
    /// How many stale <see cref="barakoCMS.Models.WorkflowFieldApplyMarker"/> rows one call removes.
    /// </summary>
    /// <remarks>
    /// Bounded so a single UpdateField invocation, which every other action here treats as fast and
    /// synchronous, cannot turn into a sweep over an unbounded backlog. A deployment that somehow
    /// accumulates more stale rows than this drains it over several calls rather than one, which is
    /// the same trade-off <c>WorkflowRunRetentionService</c> makes with its own batch size, just
    /// smaller: this runs inline with every call rather than once an hour.
    /// </remarks>
    internal const int PruneBatchSize = 50;

    /// <summary>How long a marker is worth keeping.</summary>
    /// <remarks>
    /// A marker is only ever consulted while its own run can still be reclaimed and rerun, and that
    /// ends the moment the run reaches a terminal status: <c>WorkflowRunner.RunOnceAsync</c> only
    /// ever selects a Pending or Running run, so a terminal run's attempts are never revisited. The
    /// worst case for how long that can take is <c>WorkflowRetryPolicy.MaxAttempts</c> (5) attempts,
    /// each gated by up to <c>LeaseDuration</c> (5 minutes) plus the backoff between them (up to 10
    /// minutes, with jitter): comfortably under two hours.
    ///
    /// Do not widen this to match <c>WorkflowRunRetentionService</c>'s multi-day windows (7 days
    /// succeeded, 90 failed, both configurable) by pattern-matching the two together: that policy
    /// answers a different question, how long a finished run is worth an operator's while to look
    /// at, not how long an attempt can still be reclaimed. A run row surviving past this window does
    /// not extend it either, since a terminal run is never picked up again regardless of whether its
    /// row still exists. A marker outliving its own run by weeks is dead weight with nothing left to
    /// guard, so this stays measured in hours.
    /// </remarks>
    internal static readonly TimeSpan MarkerRetention = TimeSpan.FromHours(24);

    private readonly IDocumentSession _session;
    private readonly IContentWriter _contentWriter;
    private readonly IContentLifecycleRunner _lifecycle;
    private readonly ILogger<UpdateFieldAction> _logger;
    private readonly IFileStore? _files;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Creates a new UpdateFieldAction.
    /// </summary>
    public UpdateFieldAction(
        IDocumentSession session,
        IContentWriter contentWriter,
        IContentLifecycleRunner lifecycle,
        ILogger<UpdateFieldAction> logger,
        IFileStore? files = null,
        IServiceProvider? services = null)
    {
        _services = services;
        _session = session;
        _contentWriter = contentWriter;
        _lifecycle = lifecycle;
        _logger = logger;
        _files = files;
    }

    /// <inheritdoc />
    public string Type => "UpdateField";

    public bool HonoursIdempotencyKey => true;

    // A file is read through the file store, which is the scratch one in a test run.
    public bool SafeInConfigTest => true;

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, CancellationToken ct) =>
        RunAsync(parameters, content, null, ct);

    /// <inheritdoc />
    public Task<WorkflowActionResult> RunAsync(WorkflowContext context, CancellationToken ct) =>
        RunAsync(context.Parameters, context.Content, context.RunAs, ct);

    /// <summary>
    /// Takes the type's lock, shared, then loads the entry the write is made from. Null when there is
    /// no such entry.
    /// </summary>
    /// <remarks>
    /// The entry names its type, so only the type's name is read first, to learn which lock to take.
    /// The entry is read after the lock: a field change that finished while the lock was awaited has
    /// rewritten it, and a copy read earlier holds its old shape. The lock is held until the save
    /// below, so it covers the type's definition, the save rules and the append, and a change that
    /// starts waits for this write. It comes before any hook runs, as it does for an entry update.
    /// </remarks>
    private async Task<barakoCMS.Models.Content?> LockAndLoadAsync(Guid targetId, CancellationToken ct)
    {
        var type = await _session.Query<barakoCMS.Models.Content>()
            .Where(c => c.Id == targetId)
            .Select(c => c.ContentType)
            .FirstOrDefaultAsync(ct);
        if (type is null)
        {
            return null;
        }

        await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(_session, type, ct);
        return await _session.LoadAsync<barakoCMS.Models.Content>(targetId, ct);
    }

    /// <summary>
    /// The refusal for a field that is a token, or a numbered field written with a different value,
    /// or null. Both are permanent: the same field and value fail on every retry.
    /// </summary>
    private async Task<WorkflowActionResult?> TokenOrNumberRefusalAsync(
        string field, Dictionary<string, object> data, barakoCMS.Models.Content targetContent, CancellationToken ct)
    {
        // Permanent: the field is a token on every retry. Checked whatever the value, a missing
        // one included, since an entry with no stream is written below without the writer that
        // would put the stored token back.
        var tokenKey = field.StartsWith("data.", StringComparison.OrdinalIgnoreCase) ? field.Substring(5) : field;

        barakoCMS.Models.FieldDefinition? token;
        barakoCMS.Models.ContentTypeDefinition? definition;
        try
        {
            definition = await barakoCMS.Infrastructure.Services.AccountContentTypes.ResolveAsync(_session, targetContent.ContentType, ct);
            token = definition?.Fields.FirstOrDefault(
                f => f is not null
                     && string.Equals(f.Name, tokenKey, StringComparison.OrdinalIgnoreCase)
                     && barakoCMS.Core.Validation.TokenFields.IsToken(f.Type));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load the content type for field {Field}", field);
            return WorkflowActionResult.Failure($"Could not read the content type of content {targetContent.Id} ({ex.GetType().Name}).");
        }

        if (token is not null)
        {
            return WorkflowActionResult.PermanentFailure(
                $"Field '{token.Name}' is a token, which the server generates, so a workflow cannot write it.");
        }

        // The entry's number is written once, on create, as update and rollback keep it.
        // Permanent: the same value differs on every retry.
        if (definition is not null
            && barakoCMS.Infrastructure.Services.ContentValidatorService.KeepStoredNumber(
                definition, data, targetContent, refuseDifferent: true) is { } numbered)
        {
            return WorkflowActionResult.PermanentFailure(numbered);
        }

        return null;
    }

    /// <remarks>
    /// Every early exit below used to be a bare <c>return</c> inside a catch-and-log-everything
    /// try block, so a missing Field, a target that does not exist, or a write that genuinely
    /// failed were all indistinguishable from success to whatever called this: the run recorded
    /// Succeeded and the field was never touched. That is the same class of gap #569 and #572
    /// fixed for SmsAction, EmailAction and RequestAction. A webhook answering 500, a missing
    /// parameter, a write that throws: these are outcomes this method can name, so they are
    /// <see cref="WorkflowActionResult"/> values now, and WorkflowRunner already knows what to do
    /// with a thrown exception it does not catch here (see its own remarks on
    /// <see cref="WorkflowActionResult"/>: an action that throws is still recorded as a failure).
    /// </remarks>
    private async Task<WorkflowActionResult> RunAsync(Dictionary<string, string> parameters, barakoCMS.Models.Content content, Guid? runAs, CancellationToken ct)
    {
        var targetIdStr = parameters.GetValueOrDefault("TargetId");
        var field = parameters.GetValueOrDefault("Field");
        var value = parameters.GetValueOrDefault("Value");

        if (string.IsNullOrEmpty(field))
        {
            _logger.LogWarning("UpdateField action missing required 'Field' parameter");
            // Permanent: no amount of retrying supplies a Field the workflow definition never set.
            return WorkflowActionResult.PermanentFailure("No Field parameter was configured for this UpdateField action.");
        }

        var targetId = !string.IsNullOrEmpty(targetIdStr) && Guid.TryParse(targetIdStr, out var parsedTargetId)
            ? parsedTargetId
            : content.Id;

        barakoCMS.Models.Content? targetContent;
        barakoCMS.Models.WorkflowFieldApplyMarker? marker = null;
        string? idempotencyKey = null;
        var attemptNumber = 0;

        try
        {
            // Reloaded rather than trusting the caller's copy, even when the target is the
            // triggering content the runner already loaded. The runner loads it once, right after
            // claiming the lease; if this node then runs past that lease, another node can claim,
            // run and commit before this call gets far enough to check anything, and only a load
            // taken now can see that commit.
            targetContent = await LockAndLoadAsync(targetId, ct);

            if (targetContent is not null
                && parameters.TryGetValue("IdempotencyKey", out var rawKey)
                && !string.IsNullOrWhiteSpace(rawKey)
                && parameters.TryGetValue("Attempt", out var rawAttempt)
                && int.TryParse(rawAttempt, NumberStyles.Integer, CultureInfo.InvariantCulture, out attemptNumber))
            {
                // The runner injects these onto every parameter set (see WorkflowRunner.ExecuteAsync);
                // an action invoked some other way, such as a test, leaves them out, and
                // the guard below is simply skipped for it, exactly as it always ran before this
                // existed.
                idempotencyKey = rawKey;

                // IdempotencyKey is stable across every rerun of this one action (it is derived
                // from the run id and the ordinal), so this key alone cannot tell a reclaimed rerun
                // of attempt 2 from the genuine attempt 3 that follows a real failure. Attempt can:
                // it only advances once WorkflowRunner records a terminal outcome, which is exactly
                // the write a reclaimed attempt never gets to make. Two executions of the same
                // attempt carry the same Attempt value; a retry after a real failure carries the
                // next one.
                marker = await _session.LoadAsync<barakoCMS.Models.WorkflowFieldApplyMarker>(idempotencyKey, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load content or marker for field {Field}", field);
            return WorkflowActionResult.Failure($"Could not read the content or marker for field '{field}' ({ex.GetType().Name}).");
        }

        if (targetContent is null)
        {
            _logger.LogWarning("Target content {TargetId} not found", targetId);
            return WorkflowActionResult.Failure($"Target content {targetId} was not found.");
        }

        if (WrongTypeRefusal(parameters, targetContent) is { } wrongType) return wrongType;

        // A run that acts as a user writes only what that user may write to this entry.
        if (runAs is { } user
            && await ScheduledRunIdentity.UpdateRefusalAsync(_services, _session, user, targetContent, field, value, ct) is { } denied)
            return WorkflowActionResult.PermanentFailure(denied);

        if (idempotencyKey is not null && marker is not null && marker.Attempt == attemptNumber)
        {
            _logger.LogInformation(
                "UpdateField attempt {Attempt} of {IdempotencyKey} was already applied to {TargetId}; skipping.",
                attemptNumber, idempotencyKey, targetId);
            // The field is already at the state this attempt wanted; a marker match means some
            // earlier run of this exact attempt is what put it there. That is success, not a
            // no-op nobody asked for.
            return WorkflowActionResult.Success();
        }

        var events = new List<object>();
        var dataChanged = false;

        // A copy, so the loaded document keeps the stored data until the write is accepted and the
        // lifecycle hooks below can compare the two.
        var data = new Dictionary<string, object>(targetContent.Data, targetContent.Data.Comparer);

        // Written under the key the entry already stores the field as, so a Field spelled in
        // another case replaces the value rather than adding a second key beside it.
        string? writtenKey = null;
        string KeyFor(string name) =>
            data.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name;

        // Handle nested field paths (e.g., "data.AssignedTo")
        if (field.StartsWith("data.", StringComparison.OrdinalIgnoreCase))
        {
            writtenKey = KeyFor(field.Substring(5));
            data[writtenKey] = value;
            dataChanged = true;
        }
        else if (field.Equals("Status", StringComparison.OrdinalIgnoreCase))
        {
            if (Enum.TryParse<barakoCMS.Models.ContentStatus>(value, true, out var newStatus))
            {
                events.Add(new barakoCMS.Events.ContentStatusChanged(targetContent.Id, newStatus, runAs ?? content.LastModifiedBy, DateTime.UtcNow));
            }
        }
        else
        {
            // Default to data field
            writtenKey = KeyFor(field);
            data[writtenKey] = value;
            dataChanged = true;
        }

        if (dataChanged && await TokenOrNumberRefusalAsync(field, data, targetContent, ct) is { } refused) return refused;

        if (dataChanged && value is not null)
        {
            // A parameter is text, and a money field that declares a currency takes a number. Text
            // stored there would make every later save of the entry fail, so it is read as an
            // amount here or the action fails, where the failure is seen. Every other field keeps
            // the text it was given.
            var dataKey = field.StartsWith("data.", StringComparison.OrdinalIgnoreCase) ? field.Substring(5) : field;

            barakoCMS.Models.FieldDefinition? declared;
            try
            {
                var definition = await barakoCMS.Infrastructure.Services.AccountContentTypes.ResolveAsync(_session, targetContent.ContentType, ct);
                declared = definition?.Fields.FirstOrDefault(
                    f => f is not null && string.Equals(f.Name, dataKey, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load the content type for field {Field}", field);
                return WorkflowActionResult.Failure($"Could not read the content type of content {targetContent.Id} ({ex.GetType().Name}).");
            }

            if (declared?.Rollup is not null)
            {
                return WorkflowActionResult.PermanentFailure(barakoCMS.Core.Validation.RollupFields.RefusedMessage(declared));
            }

            // A parameter is text and an inline image is an object checked byte by byte, so no value
            // this action can be given is one.
            if (declared is not null && barakoCMS.Core.Validation.InlineImageFields.Is(declared.Type))
            {
                return WorkflowActionResult.PermanentFailure(
                    $"Field '{declared.Name}' holds an inline image, which this action cannot set.");
            }

            // The parameter is one piece of text, and an entry write refuses that in a list field, so
            // storing it would make every later save of the entry fail.
            if (declared is not null && barakoCMS.Core.Validation.ReferenceFields.IsMultiple(declared))
            {
                return WorkflowActionResult.PermanentFailure(
                    $"Field '{declared.Name}' holds a list of references, and this action sets a field to one text value.");
            }

            if (barakoCMS.Core.Validation.FileFields.IsFileField(declared))
            {
                // A workflow runs for no signed-in user, so it attaches a public file or nothing,
                // which is the rule its email attachments follow. The file the entry already holds
                // stays. Permanent, and the value is not named, as for an amount below.
                bool usable;
                try
                {
                    usable = barakoCMS.Core.Validation.FileFields.Holds(targetContent.Data, declared.Name, value)
                        || (_files is not (null or NoFileStore)
                            && barakoCMS.Core.Validation.FileFields.TryReadId(value, out var fileId)
                            && await _files.FindPublicAsync(fileId, ct) is not null);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to read the file for field {Field}", field);
                    return WorkflowActionResult.Failure($"Could not read the file for field '{declared.Name}' ({ex.GetType().Name}).");
                }

                if (!usable)
                {
                    return WorkflowActionResult.PermanentFailure(
                        $"Field '{declared.Name}' takes the id of a public stored file, and the value this action was given is not one.");
                }
            }

            // An email or a choice is checked as an entry write checks it, since a value stored
            // unchecked here would be read by everything that trusts the field. The value is not
            // named, as for an amount below. What the entry already holds is not checked again.
            if (declared is not null && !barakoCMS.Core.Validation.StoredValues.IsUnchanged(declared.Name, value, targetContent))
            {
                if (string.Equals(declared.Type, "email", StringComparison.OrdinalIgnoreCase)
                    && !barakoCMS.Core.Validation.FieldTypeRegistry.IsValidValue("email", value))
                {
                    return WorkflowActionResult.PermanentFailure(
                        $"Field '{declared.Name}' takes a bare email address, and the value this action was given is not one.");
                }

                if (string.Equals(declared.Type, "choice", StringComparison.OrdinalIgnoreCase))
                {
                    if (declared.Multiple)
                    {
                        return WorkflowActionResult.PermanentFailure(
                            $"Field '{declared.Name}' holds a list of options, and this action sets a field to one text value.");
                    }

                    var accepted = (declared.Options ?? []).Where(o => o is not null).Select(o => o.Value).ToList();
                    if (!accepted.Contains(value, StringComparer.Ordinal))
                    {
                        return WorkflowActionResult.PermanentFailure(
                            $"Field '{declared.Name}' accepts {(accepted.Count == 0 ? "no values" : string.Join(", ", accepted))}, "
                            + "and the value this action was given is not one of them.");
                    }
                }
            }

            if (AmountRefusal(declared, value, data, writtenKey!) is { } notAmount) return notAmount;
            if (JsonFieldRefusal(declared, value, ActionParameters.IsStructured(parameters, "Value"), data, writtenKey!) is { } notJson) return notJson;
        }

        if (dataChanged)
        {
            // Data is replaced wholesale by Content.Apply(ContentUpdated, ...), so this carries
            // the field just set alongside everything already on the document.
            events.Insert(0, new barakoCMS.Events.ContentUpdated(
                targetContent.Id, data, runAs ?? content.LastModifiedBy, targetContent.SearchText, DateTime.UtcNow));
        }

        if (events.Count == 0)
        {
            // Nothing to apply: an unrecognised Status value. Permanent, like a missing Field:
            // the value in the workflow definition parses the same way on the fifth retry.
            return WorkflowActionResult.PermanentFailure($"'{value}' is not a recognised Status value.");
        }

        if (dataChanged)
        {
            // The same rules the Update endpoint runs, through the same session this action commits,
            // so a workflow cannot store data a person editing the entry would be refused. A Status
            // change leaves the data as stored, which is all a hook is given to check.
            IReadOnlyList<string> refusals;
            try
            {
                refusals = await _lifecycle.RunBeforeSaveAsync(
                    targetContent.ContentType, targetContent.Id, data, targetContent.Data, runAs ?? content.LastModifiedBy, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Lifecycle hooks failed for field {Field} on content {ContentId}", field, targetContent.Id);
                return WorkflowActionResult.Failure($"Could not run the save rules for content {targetContent.Id} ({ex.GetType().Name}).");
            }

            if (refusals.Count > 0)
            {
                _logger.LogWarning(
                    "Lifecycle hooks refused field {Field} on content {ContentId}", field, targetContent.Id);
                // Permanent: a hook refuses the same data on every retry.
                return WorkflowActionResult.PermanentFailure(
                    $"The save rules for content {targetContent.Id} refused this update: {string.Join(" ", refusals)}");
            }
        }

        if (await CommitAsync(targetContent, events, field, idempotencyKey, marker, attemptNumber, ct) is { } failed)
        {
            return failed;
        }

        _logger.LogInformation(
            "Updated field {Field} on content {ContentId} to value {Value}",
            field, targetContent.Id, value);

        return WorkflowActionResult.Success();
    }

    /// <summary>
    /// Writes the change and the apply marker in one save. Returns the failure, or null when the
    /// change is committed. A uniqueness rule that refuses the value is permanent, since the same
    /// value is refused the same way on a retry. Another write of the same values not yet finished is
    /// not, so that one is retried like any other failure.
    /// </summary>
    private async Task<WorkflowActionResult?> CommitAsync(
        barakoCMS.Models.Content targetContent, List<object> events, string field, string? idempotencyKey,
        barakoCMS.Models.WorkflowFieldApplyMarker? marker, int attemptNumber, CancellationToken ct)
    {
        try
        {
            if (idempotencyKey is not null)
            {
                // Staged into the same session as the content write below, so one SaveChangesAsync
                // commits the field change, this marker, and the stale ones swept up here together,
                // or none of them: Marten commits a session as one transaction across document
                // types, which is what makes the marker safe to keep in a document of its own
                // rather than needing it folded into the content write to stay atomic with it.
                await PruneStaleMarkersAsync(ct);

                marker ??= new barakoCMS.Models.WorkflowFieldApplyMarker { Key = idempotencyKey };
                marker.Attempt = attemptNumber;
                marker.AppliedAt = DateTimeOffset.UtcNow;
                _session.Store(marker);
            }

            // Optimistic rather than a plain Store: a document type keeps last-write-wins today,
            // but this stops being true the moment a type turns on optimistic concurrency, and
            // nothing here can assume it never will. That guard needs a stream to guard, though,
            // and not every Content document has one: content written straight through
            // session.Store, bypassing IContentWriter, starts no stream for it at all, the way
            // this action itself did before #571. AppendOptimisticAsync always
            // tries to append to the document's stream regardless of its content type's sourcing
            // policy, and Marten refuses to append to a stream that has never been started rather
            // than create one implicitly, so a content with no stream has nothing that call can do.
            //
            // Checked up front rather than caught after the fact: AppendOptimistic's refusal comes
            // from an actual query it runs before ever staging anything, so nothing is undone by
            // asking first instead of letting it throw.
            if (await _session.Events.FetchStreamStateAsync(targetContent.Id, ct) is not null)
            {
                await _contentWriter.AppendOptimisticAsync(targetContent, events, ct);
            }
            else
            {
                // No stream, so IContentWriter never gets a chance to apply these.
                await WriteByHandAsync(targetContent, events, ct);
            }

            await _session.SaveChangesAsync(ct);
            return null;
        }
        catch (barakoCMS.Core.Interfaces.ContentUniquenessException refused) when (!refused.IsInProgress)
        {
            // The writer has already dropped what it staged, the marker included. The text names the
            // rule and the type and nothing else, so it is safe to store and show on the run.
            _logger.LogWarning("A uniqueness rule refused field {Field} on content {ContentId}", field, targetContent.Id);
            return WorkflowActionResult.PermanentFailure($"The {targetContent.ContentType} entry was refused: {refused.Message}");
        }
        catch (Exception ex)
        {
            // The type, not the message: Value can carry whatever a workflow's template resolved
            // out of the triggering content, and this string is stored and served over the API.
            _logger.LogError(ex, "Failed to update field {Field} on content {ContentId}", field, targetContent.Id);
            return WorkflowActionResult.Failure($"Could not update field '{field}' on content {targetContent.Id} ({ex.GetType().Name}).");
        }
    }

    /// <summary>
    /// Stages the removal of up to <see cref="PruneBatchSize"/> markers past
    /// <see cref="MarkerRetention"/>, in whatever tenant partition this action's own session is
    /// scoped to.
    /// </summary>
    /// <remarks>
    /// Queued onto the caller's session rather than committed here: this only runs where the caller
    /// is about to call <c>SaveChangesAsync</c> itself, right after staging its own marker and
    /// content change, so the removals land in that same commit rather than one of their own.
    /// </remarks>
    /// <summary>
    /// Writes content that has no stream the way this action always did for it before #571: the
    /// events applied by hand and the document stored plainly, the marker staged by the caller
    /// committing with it. The writer is what applies uniqueness and marks rollup headers, and this
    /// write goes around it, so both are done here. A refusal ejects what is staged, the marker
    /// included, so a later save on this session does not record the field as applied.
    /// </summary>
    private async Task WriteByHandAsync(barakoCMS.Models.Content targetContent, List<object> events, CancellationToken ct)
    {
        var before = barakoCMS.Infrastructure.Rollups.EntryFacts.Of(targetContent);
        await ApplyByHandAsync(targetContent, events, ct);
        try
        {
            await new barakoCMS.Infrastructure.Services.ContentUniqueness(_session, _logger)
                .EnforceAsync(targetContent, ct);
        }
        catch (barakoCMS.Core.Interfaces.ContentUniquenessException)
        {
            _session.EjectAllPendingChanges();
            throw;
        }

        await barakoCMS.Infrastructure.Rollups.RollupMarks.NoteAsync(_session, before, targetContent, ct);
        _session.Store(targetContent);
    }

    /// <summary>
    /// Applies the events to content that has no stream. The writer is also what puts the server's
    /// tokens, number and computed values into an update, so the same issuer does it here, or this
    /// entry would keep a computed value that no longer matches the field just set.
    /// </summary>
    private async Task ApplyByHandAsync(barakoCMS.Models.Content targetContent, List<object> events, CancellationToken ct)
    {
        var owned = new barakoCMS.Infrastructure.Services.ContentTokenIssuer(_session, _logger);
        foreach (var @event in events)
        {
            await owned.KeepAsync(targetContent, @event, ct);
            barakoCMS.Infrastructure.Services.ContentProjection.Apply(targetContent, @event, DateTime.UtcNow);
        }
    }

    private async Task PruneStaleMarkersAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - MarkerRetention;

        var stale = await _session.Query<barakoCMS.Models.WorkflowFieldApplyMarker>()
            .Where(m => m.AppliedAt < cutoff)
            .Take(PruneBatchSize)
            .ToListAsync(ct);

        foreach (var m in stale)
        {
            _session.Delete(m);
        }
    }

    /// <summary>
    /// Stores a json field's text as the list or object it holds, or the permanent failure when it
    /// is not one JSON array or object. The value is not named, as for an amount.
    /// </summary>
    private static WorkflowActionResult? JsonFieldRefusal(
        barakoCMS.Models.FieldDefinition? declared, string value, bool structured, Dictionary<string, object> data, string key)
    {
        if (!barakoCMS.Core.Validation.JsonTextFields.Holds(declared)) return null;
        if (!structured || !barakoCMS.Core.Validation.JsonTextFields.TryRead(value, out var parsed))
            return WorkflowActionResult.PermanentFailure(barakoCMS.Core.Validation.JsonTextFields.Refusal(declared!.Name));

        data[key] = parsed;
        return null;
    }

    /// <summary>
    /// The permanent failure when the type named at save time, the type the author was held to the
    /// update right on, is not the target's type, so a target of another type is refused rather than written.
    /// </summary>
    private static WorkflowActionResult? WrongTypeRefusal(Dictionary<string, string> parameters, barakoCMS.Models.Content target)
    {
        if (!parameters.TryGetValue("ContentType", out var expectedType) || string.IsNullOrWhiteSpace(expectedType)
            || string.Equals(target.ContentType, expectedType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return WorkflowActionResult.PermanentFailure($"Target is not a '{expectedType.Trim()}' entry.");
    }

    /// <summary>
    /// Stores an amount field's text as its decimal, or the permanent failure when it is not a plain
    /// decimal with at most the field's places.
    /// </summary>
    private static WorkflowActionResult? AmountRefusal(
        barakoCMS.Models.FieldDefinition? declared, string value, Dictionary<string, object> data, string writtenKey)
    {
        if (declared is null
            || !barakoCMS.Core.Validation.MoneyFields.TryResolve(declared, out var currency, out var scale))
        {
            return null;
        }

        // Permanent, and the value is not named: it parses the same way on every retry, and
        // it can carry whatever a template resolved out of the triggering content.
        if (!barakoCMS.Core.Validation.MoneyFields.TryReadAmountText(declared, value, out var amount))
        {
            return WorkflowActionResult.PermanentFailure(
                $"Field '{declared.Name}' holds an amount in {currency}, and the value this action was given is not a plain decimal number.");
        }

        if (!barakoCMS.Core.Validation.MoneyFields.Fits(amount, scale))
        {
            return WorkflowActionResult.PermanentFailure(
                $"Field '{declared.Name}' holds an amount in {currency} with at most {scale} decimal "
                + $"{(scale == 1 ? "place" : "places")}, and the value this action was given has more.");
        }

        data[writtenKey] = amount;

        return null;
    }
}
