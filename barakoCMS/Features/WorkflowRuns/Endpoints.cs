using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Caching;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Models;
using FastEndpoints;
using barakoCMS.Features.Workflows;
using Marten;
using Marten.Linq.MatchesSql;
using System.Text.Json.Serialization;
using barakoCMS.Features.Content.Counts;

namespace barakoCMS.Features.WorkflowRuns;

internal sealed class RunResponse
{
    public Guid Id { get; init; }
    public Guid WorkflowDefinitionId { get; init; }
    public string WorkflowName { get; init; } = string.Empty;
    public Guid ContentId { get; init; }
    public string ContentType { get; init; } = string.Empty;

    /// <summary>
    /// The title of the entry the run points at, as this caller may read it. Null when the caller
    /// may not read the entry, when it was erased, when its title is masked from them, and on an
    /// entry with no title. Untrusted text: it is an author's value with control and format
    /// characters removed, so a console shows it as text and never as markup.
    /// </summary>
    public string? ContentTitle { get; init; }
    public string TriggerEvent { get; init; } = string.Empty;

    /// <summary>What runs it. Null for the built-in runner.</summary>
    public string? Executor { get; init; }

    /// <summary>The name of a <see cref="RunStatus"/>.</summary>
    /// <remarks>
    /// A string on the wire. The attribute tells the OpenAPI document which names it can be, which
    /// a string alone does not say, and changes nothing that is serialised.
    /// </remarks>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(RunStatus))]
    public string Status { get; init; } = nameof(RunStatus.Pending);
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }

    /// <summary>When the run was told to stop. Null for a run nobody stopped.</summary>
    public DateTimeOffset? CancelledAt { get; init; }

    /// <summary>
    /// The <c>X-Correlation-ID</c> of the request that caused the run. Null when no request did,
    /// and on a run queued before the id was kept.
    /// </summary>
    public string? CorrelationId { get; init; }
    public List<AttemptResponse> Actions { get; init; } = new();

    /// <summary>
    /// When the run last changed. Null on a run last written before this was kept. This is what
    /// <c>changedSince</c> on the list orders by.
    /// </summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>The user who started the run by hand. Null for a run an event started.</summary>
    public Guid? StartedBy { get; init; }

    /// <summary>For a run a schedule started, the due time it is for. Null for every other run.</summary>
    public DateTimeOffset? ScheduledFor { get; init; }

    /// <summary>For a scheduled run, the due time before <see cref="ScheduledFor"/>. Null when there was none.</summary>
    public DateTimeOffset? ScheduledPreviousFor { get; init; }

    /// <summary>When an operator abandoned the run. Null for a run nobody abandoned.</summary>
    public DateTimeOffset? AbandonedAt { get; init; }

    /// <summary>
    /// Compensating, Compensated or Incomplete once the run is rolled back, and null for a run that
    /// never was. Incomplete is a run where something that went out was not undone.
    /// </summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(RunCompensation), IsNullable = true)]
    public string? Compensation { get; init; }

    /// <summary>
    /// What a parked run waits for and until when. Null for a run that is not parked. The wait of an
    /// action that was resumed is on the action.
    /// </summary>
    public WaitResponse? Wait { get; init; }

    /// <summary>The run with its entry's title as the caller may read it.</summary>
    public static async Task<RunResponse> FromWithTitleAsync(
        WorkflowRun r, IQuerySession session, HttpContext http, System.Security.Claims.ClaimsPrincipal caller, CancellationToken ct)
    {
        var titles = await RunContentTitles.ResolveAsync(session, http, caller, [r.ContentId], ct);
        return From(r, titles.GetValueOrDefault(r.ContentId));
    }

    public static RunResponse From(WorkflowRun r, string? contentTitle = null) => new()
    {
        ContentTitle = contentTitle,
        Id = r.Id,
        WorkflowDefinitionId = r.WorkflowDefinitionId,
        WorkflowName = r.WorkflowName,
        ContentId = r.ContentId,
        ContentType = r.ContentType,
        TriggerEvent = r.TriggerEvent,
        Executor = r.Executor,
        Status = r.Status.ToString(),
        CreatedAt = r.CreatedAt,
        CompletedAt = r.CompletedAt,
        CancelledAt = r.CancelledAt,
        CorrelationId = barakoCMS.Infrastructure.Tracing.Correlation.Normalise(r.CorrelationId),
        UpdatedAt = r.UpdatedAt == default ? null : r.UpdatedAt,
        StartedBy = r.StartedBy,
        ScheduledFor = AsUtc(r.ScheduledFor),
        ScheduledPreviousFor = AsUtc(r.ScheduledPreviousFor),
        Actions = r.Actions.OrderBy(a => a.Ordinal).Select(AttemptResponse.From).ToList(),
        AbandonedAt = r.AbandonedAt,
        Compensation = r.Compensation?.ToString(),
        Wait = r.Actions.FirstOrDefault(a => a.Status == AttemptStatus.Parked)?.Wait is { } open ? WaitResponse.From(open) : null,
    };

    // Stored as UTC. Marten can read it back unspecified, which is pinned to UTC; a local value is converted.
    private static DateTimeOffset? AsUtc(DateTime? at) => at switch
    {
        null => null,
        { Kind: DateTimeKind.Local } t => new DateTimeOffset(t.ToUniversalTime()),
        { } t => new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc)),
    };
}

/// <summary>
/// One action's outcome as the API describes it.
/// </summary>
/// <remarks>
/// No response body and no resolved parameters. A 401 from an OAuth provider frequently contains
/// the credential that was sent, and a resolved parameter is where a connector's token would land
/// if one ever leaked into a template. The status code, the reason and the timing are what an
/// operator deciding whether to retry actually needs.
/// </remarks>
internal sealed class AttemptResponse
{
    public int Ordinal { get; init; }
    public string ActionType { get; init; } = string.Empty;

    /// <summary>
    /// The workflow's label for this action as it was when the run was queued, so a later rename
    /// does not rewrite it. Null when the action had none.
    /// </summary>
    public string? Label { get; init; }

    /// <summary>The name of an <see cref="AttemptStatus"/>.</summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(AttemptStatus))]
    public string Status { get; init; } = nameof(AttemptStatus.Pending);
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public int? ResponseStatus { get; init; }
    public string? Error { get; init; }
    public bool? Retryable { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public long? DurationMs { get; init; }

    /// <summary>
    /// Every try of this action, oldest first, up to 20. A run written before the history was kept
    /// shows one entry built from what it has.
    /// </summary>
    public List<AttemptEntryResponse> History { get; init; } = new();

    /// <summary>How many older tries were dropped to stay within the cap. Zero until there are more than 20.</summary>
    public int DroppedAttempts { get; init; }

    /// <summary>Continue or Halt, as copied from the workflow when the run was queued.</summary>
    public string OnFailure { get; init; } = nameof(WorkflowFailurePolicy.Continue);

    /// <summary>
    /// On a Skipped action, the ordinal of the action whose failure skipped it. Null otherwise, and
    /// for an action skipped because the content no longer exists.
    /// </summary>
    public int? HaltedBy { get; init; }

    /// <summary>
    /// The outputs the action produced that the workflow captures, once it has succeeded. Null
    /// otherwise. Nothing the workflow did not name is ever stored, so nothing else can be here.
    /// </summary>
    public Dictionary<string, string>? Outputs { get; init; }

    /// <summary>
    /// The undoing of this action once the run is rolled back and it had succeeded. Null otherwise.
    /// A status of NotDeclared is an action nothing could undo.
    /// </summary>
    public CompensationResponse? Compensation { get; init; }

    /// <summary>
    /// What the action waits for, or waited for, once it has parked. Null for an action that never did.
    /// </summary>
    public WaitResponse? Wait { get; init; }

    /// <summary>A ForEach step's outputs without the two that count what its query read.</summary>
    private static Dictionary<string, string>? WithoutReadCounts(string? actionType, Dictionary<string, string>? outputs) =>
        outputs is null || !string.Equals(actionType, "ForEach", StringComparison.Ordinal)
            ? outputs
            : outputs.Where(o => o.Key is not ("matched" or "skipped")).ToDictionary(o => o.Key, o => o.Value);

    public static AttemptResponse From(WorkflowActionAttempt a) => new()
    {
        Ordinal = a.Ordinal,
        ActionType = a.ActionType,
        Label = a.Label,
        Status = a.Status.ToString(),
        Attempts = a.Attempts,
        NextAttemptAt = a.NextAttemptAt,
        ResponseStatus = a.ResponseStatus,
        Error = a.Error,
        Retryable = a.Retryable,
        CompletedAt = a.CompletedAt,
        DurationMs = a.DurationMs,
        History = a.HistoryOrSynthetic(out var dropped).Select(AttemptEntryResponse.From).ToList(),
        DroppedAttempts = dropped,
        OnFailure = a.OnFailure.ToString(),
        HaltedBy = a.HaltedBy,
        // A Query step's values are entry data read as another user, so the run record serves none
        // of them. The next step still reads them from the stored attempt. A ForEach step's counts
        // of what the query matched and what it skipped say how much that reader could see, so those
        // two are held back the same way, and the counts of runs it staged are served.
        Outputs = a.ActionType == "Query" ? null : WithoutReadCounts(a.ActionType, a.Outputs),
        Compensation = a.Compensation is { } undo ? CompensationResponse.From(undo, a.Compensate?.Type) : null,
        Wait = a.Wait is { } wait ? WaitResponse.From(wait, a.Status == AttemptStatus.Parked) : null,
    };
}

/// <summary>
/// What a step waits for. The key a signal finds it by is not served: it can be an entry id or another
/// module's reference, and the description says what the wait is for.
/// </summary>
internal sealed class WaitResponse
{
    /// <summary>The wait trigger, such as <c>EntryState</c>.</summary>
    public string Kind { get; init; } = string.Empty;

    /// <summary>What the step waits for, in a sentence.</summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>The value it waits to see, such as the state, or null for any.</summary>
    public string? Expect { get; init; }

    /// <summary>When the wait ends if nothing resumed the run first.</summary>
    public DateTimeOffset Deadline { get; init; }

    /// <summary>When the run was parked.</summary>
    public DateTimeOffset? ParkedAt { get; init; }

    /// <summary>
    /// The name of a <see cref="WorkflowResume"/>: what ended the wait. Null while it is open, and for a poll that came
    /// due, which does not end it.
    /// </summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(WorkflowResume), IsNullable = true)]
    public string? ResumedBy { get; init; }

    /// <summary>When the wait ended. Null while it is open.</summary>
    public DateTimeOffset? ResumedAt { get; init; }

    /// <summary>For a wait that polls, how its polls stand. Null for every other wait.</summary>
    public WaitPollResponse? Poll { get; init; }

    /// <summary>
    /// For a Decision that was answered, the id of the option chosen. Never the user who chose it.
    /// Null for every other wait.
    /// </summary>
    public string? Answer { get; init; }

    /// <param name="w">The wait.</param>
    /// <param name="parked">Whether the step is parked now. A poll is due only while it is.</param>
    public static WaitResponse From(WorkflowWait w, bool parked = true) => new()
    {
        Kind = w.Kind,
        Description = w.Description,
        Expect = w.Expect,
        Deadline = w.Deadline,
        ParkedAt = w.ParkedAt,
        ResumedBy = w.ResumedBy is WorkflowResume.Poll ? null : w.ResumedBy?.ToString(),
        ResumedAt = w.ResumedBy is WorkflowResume.Poll ? null : w.ResumedAt,
        Poll = w.Poll is { } poll ? WaitPollResponse.From(poll, w, parked) : null,
        Answer = w.Kind == barakoCMS.Features.Workflows.Decisions.DecisionTasks.Kind && w.ResumedBy == WorkflowResume.ConditionMet
            ? w.Received?.GetValueOrDefault(barakoCMS.Features.Workflows.Decisions.DecisionTasks.OptionKey)
            : null,
    };
}

/// <summary>
/// How the polls of a waiting step stand: when, how many, and how the last one went. Numbers, a name and the
/// request's slug only, so nothing a service answered is in it.
/// </summary>
internal sealed class WaitPollResponse
{
    /// <summary>The slug of the stored request a <c>Poll</c> wait sends. Null for a wait of another kind that polls.</summary>
    public string? Request { get; init; }

    /// <summary>The seconds between two polls.</summary>
    public int IntervalSeconds { get; init; }

    /// <summary>How many polls were made, bad ones and the one that ended the wait included.</summary>
    public int Polls { get; init; }

    /// <summary>The most polls the wait makes, the one at its deadline included. At most 500. Null when it cannot be told.</summary>
    public long? MaxPolls { get; init; }

    /// <summary>When the last poll ended. Null before the first.</summary>
    public DateTimeOffset? LastPolledAt { get; init; }

    /// <summary>The name of a <see cref="WorkflowPollOutcome"/>: how the last poll went. Null before the first.</summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(WorkflowPollOutcome), IsNullable = true)]
    public string? LastOutcome { get; init; }

    /// <summary>The HTTP status of the last poll, when it had one.</summary>
    public int? LastHttpStatus { get; init; }

    /// <summary>When the next poll is due. Null when none is due before the deadline, which polls once more.</summary>
    public DateTimeOffset? NextPollAt { get; init; }

    public static WaitPollResponse From(WorkflowWaitPoll poll, WorkflowWait wait, bool parked = true) => new()
    {
        Request = wait.Kind == barakoCMS.Features.Workflows.PollWaitTrigger.KindName ? wait.Key : null,
        IntervalSeconds = poll.EverySeconds,
        Polls = poll.Count,
        MaxPolls = wait.ParkedAt is { } parkedAt && poll.EverySeconds > 0
            ? Math.Min(barakoCMS.Features.Workflows.WorkflowWaitLimits.MaxPollsPerWait,
                barakoCMS.Features.Workflows.WorkflowWaitLimits.PollsIn(
                    TimeSpan.FromMinutes(Math.Round((wait.Deadline - parkedAt).TotalMinutes)), TimeSpan.FromSeconds(poll.EverySeconds)))
            : null,
        LastPolledAt = poll.LastAt,
        LastOutcome = poll.LastOutcome?.ToString(),
        LastHttpStatus = poll.LastHttpStatus,
        NextPollAt = parked && wait.ResumedBy is null ? poll.NextAt : null,
    };
}

/// <summary>One try of an action. The error is the redacted one, the same text the attempt holds.</summary>
internal sealed class AttemptEntryResponse
{
    public int Number { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>The name of an <see cref="AttemptStatus"/>.</summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(AttemptStatus))]
    public string Outcome { get; init; } = nameof(AttemptStatus.Failed);
    public int? ResponseStatus { get; init; }
    public string? Error { get; init; }
    public bool? Retryable { get; init; }
    public long? DurationMs { get; init; }

    public static AttemptEntryResponse From(WorkflowAttemptEntry e) => new()
    {
        Number = e.Number,
        StartedAt = e.StartedAt,
        FinishedAt = e.FinishedAt,
        Outcome = e.Outcome.ToString(),
        ResponseStatus = e.ResponseStatus,
        Error = e.Error,
        Retryable = e.Retryable,
        DurationMs = e.DurationMs,
    };
}

/// <summary>One action's compensation, as the API describes it. No parameters, for the reason an attempt has none.</summary>
internal sealed class CompensationResponse
{
    /// <summary>The action type that undoes it. Null when none is declared.</summary>
    public string? ActionType { get; init; }

    /// <summary>The name of a <see cref="CompensationStatus"/>.</summary>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(CompensationStatus))]
    public string Status { get; init; } = nameof(CompensationStatus.Pending);
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public long? DurationMs { get; init; }

    public static CompensationResponse From(CompensationState c, string? actionType) => new()
    {
        ActionType = actionType,
        Status = c.Status.ToString(),
        Attempts = c.Attempts,
        NextAttemptAt = c.NextAttemptAt,
        Error = c.Error,
        CompletedAt = c.CompletedAt,
        DurationMs = c.DurationMs,
    };
}

internal sealed class ListRunsRequest : ListRequest
{
    /// <summary>
    /// The name of a <see cref="RunStatus"/>, in any case, or several separated by commas such as
    /// <c>Running,Pending</c>. Left out, every status is listed.
    /// </summary>
    /// <remarks>
    /// Bound as a string so the handler keeps its own refusal for a name it does not know. Nullable
    /// is said on the attribute because without it the document marks the filter as required.
    /// </remarks>
    [NJsonSchema.Annotations.JsonSchemaType(typeof(RunStatus), IsNullable = true)]
    public string? Status { get; set; }
    public Guid? ContentId { get; set; }

    /// <summary>Only the runs of this workflow. Left out, every workflow's runs are listed.</summary>
    public Guid? WorkflowId { get; set; }

    /// <summary>
    /// A cursor from an earlier response, or a timestamp for the first call. Left out, the list is
    /// newest first as before. Given, only runs changed after it are listed, oldest change first.
    /// </summary>
    public string? ChangedSince { get; set; }

    /// <summary>
    /// Count <c>statusCounts</c> over the runs created in the last <c>24h</c>, <c>7d</c> or <c>30d</c>.
    /// Not with <c>from</c> or <c>to</c>. The runs listed are not narrowed by it.
    /// </summary>
    public string? Range { get; set; }

    /// <summary>Count only runs created at or after this time, ISO 8601, read as UTC when it has no zone. <c>to</c> defaults to now.</summary>
    public string? From { get; set; }

    /// <summary>Count only runs created before this time. Needs <c>from</c>.</summary>
    public string? To { get; set; }

    /// <summary>
    /// <c>hour</c> or <c>day</c>: also return <c>series</c>, the window cut into buckets of that
    /// size. Needs a window.
    /// </summary>
    public string? Series { get; set; }
}

/// <summary>One bucket of a run series.</summary>
internal sealed class RunSeriesBucket
{
    /// <summary>Where the bucket starts.</summary>
    public DateTimeOffset Start { get; set; }

    /// <summary>Runs created in the bucket, of any status.</summary>
    public int Total { get; set; }

    /// <summary>Runs created in the bucket by status, every status present with zero where there are none.</summary>
    public Dictionary<string, int> Counts { get; set; } = new();
}

// The page fields are declared here and not inherited from PaginatedResponse, because a derived
// type is published as an allOf, which a contract diff reads as every page field removed.
/// <summary>A page of workflow runs with counts by status.</summary>
internal sealed class RunListResponse
{
    /// <summary>Items for the current page</summary>
    public IReadOnlyList<RunResponse> Items { get; set; } = Array.Empty<RunResponse>();

    /// <summary>Current page number (1-indexed)</summary>
    public int Page { get; set; }

    /// <summary>Number of items per page</summary>
    public int PageSize { get; set; }

    /// <summary>Total number of items across all pages</summary>
    public int TotalItems { get; set; }

    /// <summary>Total number of pages</summary>
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling(TotalItems / (double)PageSize) : 0;

    /// <summary>Whether there is a next page</summary>
    public bool HasNextPage => Page < TotalPages;

    /// <summary>Whether there is a previous page</summary>
    public bool HasPreviousPage => Page > 1;

    /// <summary>
    /// How many runs have each status under the content and workflow filters, whatever the status filter
    /// and the page, each counted up to <see cref="StatusCountCap"/>. Every status is present, with zero
    /// where there are none. Null when <c>changedSince</c> was given, since a poll reads what changed and
    /// a count would add a scan to each one.
    /// </summary>
    public Dictionary<string, int>? StatusCounts { get; set; }

    /// <summary>
    /// Only when a window was asked for: the window <c>statusCounts</c> was counted over.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WindowInfo? Window { get; set; }

    /// <summary>
    /// Only when a window was asked for: the same counts for the window of the same length that
    /// ended where this one starts, so a delta is the difference of the two.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? PreviousStatusCounts { get; set; }

    /// <summary>
    /// Only when <c>series</c> was asked for: one entry per bucket, oldest first, always the same
    /// number for the same window.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RunSeriesBucket>? Series { get; set; }

    /// <summary>
    /// The most runs <see cref="StatusCounts"/> counts for one status. Null when <see cref="StatusCounts"/> is.
    /// </summary>
    public int? StatusCountCap { get; set; }

    /// <summary>
    /// The statuses that have more runs than <see cref="StatusCountCap"/>, so their entry in
    /// <see cref="StatusCounts"/> is that many or more. Empty when every count is exact. Null when
    /// <see cref="StatusCounts"/> is.
    /// </summary>
    public List<string>? StatusCountsCapped { get; set; }

    /// <summary>
    /// Pass back as <c>changedSince</c> to read what changed after this response. Present only when
    /// <c>changedSince</c> was given.
    /// </summary>
    public string? Cursor { get; set; }

    /// <summary>
    /// Succeeded runs that finished before this are removed by the retention sweep. Null when the
    /// sweep is off or keeps them forever.
    /// </summary>
    public DateTimeOffset? SucceededRetainedFrom { get; set; }

    /// <summary>The same for failed, partially failed and cancelled runs.</summary>
    public DateTimeOffset? FailedRetainedFrom { get; set; }
}

internal static class RunGate
{
    internal const string BadIdMessage = "The run id is not a GUID.";

    internal static bool TryParseId(string? raw, out Guid id) => Guid.TryParse(raw, out id);

    /// <summary>
    /// The names that gated the run endpoints before capabilities, kept as the legacy fallback for
    /// both <see cref="SystemCapabilities.ViewWorkflowRuns"/> and
    /// <see cref="SystemCapabilities.RetryWorkflowActions"/>: the same pair gated reading and
    /// retrying, so the fallback preserves what the names already opened while the split decides
    /// what a role created at runtime can be given.
    /// </summary>
    internal static readonly IReadOnlyList<string> LegacyRoles = CapabilityGate.AdminLegacyRoles;
}

internal sealed class ListRunsEndpoint(
    IQuerySession session,
    IConfiguration config,
    TimeProvider clock) : Endpoint<ListRunsRequest, RunListResponse>
{
    public override void Configure()
    {
        Get("/api/workflow-runs");
        Definition.RequireCapability(SystemCapabilities.ViewWorkflowRuns, RunGate.LegacyRoles);
    }

    /// <summary>
    /// The statuses asked for: none for a missing or blank value, one for a name, several for a
    /// comma list.
    /// </summary>
    private IReadOnlyList<RunStatus> ParseStatuses(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];

        if (!text.Contains(','))
        {
            return [ParseOne(text)];
        }

        // Each part has to be a name. Enum parsing alone reads a comma as a combination of flags,
        // which is not a list of statuses.
        var statuses = new List<RunStatus>();
        foreach (var part in text.Split(','))
        {
            var name = part.Trim();
            if (!Enum.GetNames<RunStatus>().Contains(name, StringComparer.OrdinalIgnoreCase)) Refuse();
            var status = ParseOne(name);
            if (!statuses.Contains(status)) statuses.Add(status);
        }

        return statuses;
    }

    private RunStatus ParseOne(string text)
    {
        if (!Enum.TryParse<RunStatus>(text, ignoreCase: true, out var parsed))
        {
            Refuse();
        }

        return parsed;
    }

    private void Refuse() =>
        // Refused rather than ignored. A filter that is silently dropped returns more rows
        // than the caller asked for, and they cannot tell that from "no matches".
        ThrowError($"Status must be one of: {string.Join(", ", Enum.GetNames<RunStatus>())}.", 400);

    private RunListResponse EmptyPageAfter(ListRunsRequest req)
    {
        var now = clock.GetUtcNow();
        var windows = WorkflowRunRetentionService.ReadWindows(config);
        var sweeping = WorkflowRunRetentionService.IsEnabled(config);
        return new RunListResponse
        {
            Items = [],
            Page = req.Page,
            PageSize = req.PageSize,
            TotalItems = 0,
            StatusCounts = null,
            Cursor = RunCursor.Start(now).ToString(),
            SucceededRetainedFrom = sweeping && windows.SucceededDays > 0 ? now.AddDays(-windows.SucceededDays) : null,
            FailedRetainedFrom = sweeping && windows.FailedDays > 0 ? now.AddDays(-windows.FailedDays) : null,
        };
    }

    private static IQueryable<WorkflowRun> FilterRuns(
        IQuerySession session, ListRunsRequest req, IReadOnlyList<RunStatus> statuses, RunCursor? since)
    {
        var query = session.Query<WorkflowRun>().AsQueryable();
        if (statuses.Count == 1)
        {
            var s = statuses[0];
            query = query.Where(r => r.Status == s);
        }
        else if (statuses.Count > 1)
        {
            query = query.Where(AnyOf(statuses));
        }

        if (req.ContentId is { } contentId) query = query.Where(r => r.ContentId == contentId);
        if (req.WorkflowId is { } workflowId) query = query.Where(r => r.WorkflowDefinitionId == workflowId);

        if (since is { } from)
        {
            return query
                .Where(r => r.MatchesSql(RunCursor.AfterSql, from.At.UtcDateTime, from.At.UtcDateTime, from.Id))
                .OrderBy(r => r.UpdatedAt)
                .ThenBy(r => r.Id);
        }

        return query.OrderByDescending(r => r.CreatedAt);
    }

    private sealed record RunTally(
        CountWindow? Window,
        Dictionary<string, int>? Counts,
        Dictionary<string, int>? Previous,
        List<RunSeriesBucket>? Series,
        int? Cap = null,
        List<string>? Capped = null)
    {
        /// <summary>What a window adds to the ETag: where it is, and the counts and buckets in it.</summary>
        public string ETagSuffix() => Window is null || Previous is null
            ? ""
            : $":{Window.From.UtcTicks}:{Window.To.UtcTicks}:{Window.Bucket?.Ticks}"
              + $":{string.Join(',', Previous.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Value))}"
              + $":{string.Join(',', Series?.Select(b => b.Total) ?? [])}";
    }

    /// <summary>
    /// The counts of the response. A poll reads what changed and carries no counts, so a window has
    /// nothing to count there and is not checked either.
    /// </summary>
    private async Task<RunTally> TallyAsync(ListRunsRequest req, bool counting, DateTimeOffset now, CancellationToken ct)
    {
        if (!counting) return new RunTally(null, null, null, null);

        var (window, refusal) = CountWindow.Resolve(req.Range, req.From, req.To, req.Series, now, CountWindow.ClockSlack);
        if (refusal is not null) ThrowError(refusal, 400);

        if (window is null)
        {
            var all = await RunQueries.CountByStatusAsync(session, req.ContentId, req.WorkflowId, ct);
            return new RunTally(null, all.Counts, null, null, all.Cap, all.Capped);
        }

        var cells = await RunQueries.CountWindowAsync(session, req.ContentId, req.WorkflowId, window, ct);
        var series = window.Bucket is null
            ? null
            : Enumerable.Range(0, window.Buckets).Select(i =>
            {
                var bucket = RunQueries.ByStatus(s => cells.At(i, (int)s));
                return new RunSeriesBucket { Start = window.BucketStart(i), Total = bucket.Values.Sum(), Counts = bucket };
            }).ToList();

        return new RunTally(
            window,
            RunQueries.ByStatus(s => cells.Current((int)s)),
            RunQueries.ByStatus(s => cells.Previous((int)s)),
            series);
    }

    /// <summary>
    /// <c>Status == a || Status == b ...</c>, written out as the comparisons a single status makes, so
    /// the query translates the way the single-status one does.
    /// </summary>
    private static System.Linq.Expressions.Expression<Func<WorkflowRun, bool>> AnyOf(IReadOnlyList<RunStatus> statuses)
    {
        var run = System.Linq.Expressions.Expression.Parameter(typeof(WorkflowRun), "r");
        var status = System.Linq.Expressions.Expression.Property(run, nameof(WorkflowRun.Status));
        var any = statuses
            .Select(s => (System.Linq.Expressions.Expression)System.Linq.Expressions.Expression.Equal(
                status, System.Linq.Expressions.Expression.Constant(s)))
            .Aggregate(System.Linq.Expressions.Expression.OrElse);
        return System.Linq.Expressions.Expression.Lambda<Func<WorkflowRun, bool>>(any, run);
    }

    public override async Task HandleAsync(ListRunsRequest req, CancellationToken ct)
    {
        var status = ParseStatuses(req.Status);

        RunCursor? since = null;
        if (req.ChangedSince is not null)
        {
            if (!RunCursor.TryParse(req.ChangedSince, out var cursor))
            {
                ThrowError("ChangedSince must be a cursor from an earlier response or a timestamp.", 400);
                return;
            }

            var latest = clock.GetUtcNow().AddDays(1);
            if (cursor.At > latest || cursor.Anchor > latest)
            {
                // Nothing can have changed after a time that has not come, and the margin arithmetic
                // never sees a value this far out. Answered as 5.3 did, with an empty page, and a cursor a client
                // can follow from here.
                await Send.ResponseAsync(EmptyPageAfter(req), cancellation: ct);
                return;
            }

            since = cursor;
        }

        var now = clock.GetUtcNow();
        var tally = await TallyAsync(req, since is null, now, ct);

        var query = FilterRuns(session, req, status, since);

        var page = await query.ToPagedResponseAsync(req, ct);

        var windows = WorkflowRunRetentionService.ReadWindows(config);
        var sweeping = WorkflowRunRetentionService.IsEnabled(config);
        var titles = await RunContentTitles.ResolveAsync(
            session, HttpContext, User, page.Items.Select(r => r.ContentId), ct);
        var items = page.Items.Select(r => RunResponse.From(r, titles.GetValueOrDefault(r.ContentId))).ToList();

        var etag = RunListETag.Compute(HttpContext, items, page.Page, page.PageSize, page.TotalItems, tally.Counts, tally.Cap, tally.Capped,
            $"{sweeping}:{windows.SucceededDays}:{windows.FailedDays}" + tally.ETagSuffix());
        HttpContext.Response.Headers.ETag = etag;
        HttpContext.Response.Headers.CacheControl = "private, no-cache";
        if (DeliveryCache.IsNotModified(HttpContext.Request, etag, null))
        {
            // Sent through FastEndpoints so it knows a response went out. Setting the status alone
            // let it add its own 204 when HandleAsync returned.
            await Send.ResultAsync(Results.StatusCode(StatusCodes.Status304NotModified));
            return;
        }

        await Send.ResponseAsync(new RunListResponse
        {
            Items = items,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalItems = page.TotalItems,
            StatusCounts = tally.Counts,
            Window = tally.Window is { } window ? new WindowInfo(window.From, window.To) : null,
            PreviousStatusCounts = tally.Previous,
            Series = tally.Series,
            StatusCountCap = tally.Cap,
            StatusCountsCapped = tally.Capped,
            Cursor = since is { } input
                ? RunCursor.Next(input, page.Items, req.Skip + page.Items.Count < page.TotalItems, now).ToString()
                : null,
            SucceededRetainedFrom = sweeping && windows.SucceededDays > 0 ? now.AddDays(-windows.SucceededDays) : null,
            FailedRetainedFrom = sweeping && windows.FailedDays > 0 ? now.AddDays(-windows.FailedDays) : null,
        }, cancellation: ct);
    }
}

internal sealed class GetRunEndpoint(IQuerySession session) : EndpointWithoutRequest<RunResponse>
{
    public override void Configure()
    {
        Get("/api/workflow-runs/{id}");
        Definition.RequireCapability(SystemCapabilities.ViewWorkflowRuns, RunGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!RunGate.TryParseId(Route<string>("id"), out var id))
        {
            ThrowError(RunGate.BadIdMessage, 400);
            return;
        }

        var run = await session.LoadAsync<WorkflowRun>(id, ct);
        if (run is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await Send.ResponseAsync(await RunResponse.FromWithTitleAsync(run, session, HttpContext, User, ct), cancellation: ct);
    }
}

/// <summary>
/// Queues one action of a run to be attempted again.
/// </summary>
/// <remarks>
/// Deliberately does not execute. Pressing retry queues the attempt and the runner picks it up, so
/// a slow provider cannot hold an HTTP request open and a retry behaves exactly like the original.
///
/// An action that already succeeded is refused: the whole reason a run records each action
/// separately is so that retrying a failed third one does not re-send the first two.
///
/// Retrying an action that halted its run is the resume: the actions its failure skipped are queued
/// again behind it, and run once it succeeds. One of those skipped actions is refused on its own,
/// since running it is running past the failure.
/// </remarks>
internal sealed class RetryAttemptEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<RunResponse>
{
    public override void Configure()
    {
        Post("/api/workflow-runs/{id}/actions/{ordinal}/retry");
        // Its own capability, not the one that reads runs. This queues a real attempt: the mail is
        // sent, the third party is called. Reading a run to answer "did it go out" must not carry
        // the ability to make it go out again.
        Definition.RequireCapability(SystemCapabilities.RetryWorkflowActions, RunGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!RunGate.TryParseId(Route<string>("id"), out var id))
        {
            ThrowError(RunGate.BadIdMessage, 400);
            return;
        }

        if (!int.TryParse(Route<string>("ordinal"), out var ordinal))
        {
            ThrowError("The ordinal is not a number.", 400);
            return;
        }

        var run = await session.LoadAsync<WorkflowRun>(id, ct);
        if (run is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var attempt = run.Actions.FirstOrDefault(a => a.Ordinal == ordinal);
        if (attempt is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (Refusal(run, attempt) is { } refusal)
        {
            ThrowError(refusal, 409);
            return;
        }

        // The runner cancels a run whose workflow is switched off, so a retry accepted here would
        // send nothing and leave the run Cancelled, which can never be retried again. Refused
        // before anything is written, so the run keeps its status and can be retried once the
        // workflow is on. A workflow that was deleted must not fire again through a retry either.
        //
        // Under the lock a delete of the workflow takes, so the check below and the save cannot
        // straddle one: the delete either sees the attempt queued here and cancels it, or has
        // already committed and the workflow is gone.
        await barakoCMS.Features.Workflows.WorkflowDefinitionLock.TakeAsync(session, run.WorkflowDefinitionId, ct);

        var workflow = await session.LoadAsync<WorkflowDefinition>(run.WorkflowDefinitionId, ct);
        if (workflow is null)
        {
            ThrowError("The workflow that run belonged to has been deleted, so its actions are not run again.", 409);
            return;
        }

        if (!workflow.Enabled || workflow.Imported)
        {
            ThrowError(!workflow.Enabled ? "That workflow is switched off. Switch it on first, then retry." : barakoCMS.Features.Workflows.ScheduledRunIdentity.ImportedWorkflowRefusal, 409);
            return;
        }

        // Read before the reset. Retrying an Unknown is a decision to risk sending twice, and the
        // audit entry below is the record of who made it; reading the field afterwards would have
        // recorded every retry as ordinary.
        var wasUnknown = attempt.Status == AttemptStatus.Unknown;

        // The same decision for a failure the runner recorded as permanent: nothing about it changes
        // on its own, and a Conditional marked permanent re-sends the child that already went out.
        // Allowed, because an operator who fixed the configuration has a reason to re-drive it, and
        // recorded, so the audit trail says it was retried knowing that.
        //
        // A failure recorded before retryable existed, or by a path that did not set it, says
        // nothing either way. The audit entry then leaves wasPermanent out rather than claiming the
        // failure was transient, which keeps the value a boolean wherever it is present.
        bool? wasPermanent = attempt.Status != AttemptStatus.Failed
            ? false
            : attempt.Retryable is { } retryable ? !retryable : null;

        // Counted before the reset too. Retrying an action that halted its run queues the actions
        // its failure skipped, and the audit entry says how many more this retry set going.
        var skippedBehind = run.Actions.Count(a => a.Status == AttemptStatus.Skipped && a.HaltedBy == ordinal);

        ResetAttempt(attempt);
        // The count is not reset. A retried action that keeps failing should still stop, and an
        // operator who wants more than the cap allows is asking for a different decision from the
        // one this button makes.
        run.CompletedAt = null;
        run.ResumeAfter(ordinal);
        run.Recompute();
        session.Update(run);

        var metadata = new Dictionary<string, object>
        {
            ["workflow"] = run.WorkflowName,
            ["ordinal"] = ordinal,
            ["actionType"] = attempt.ActionType,
            ["wasUnknown"] = wasUnknown,
        };
        if (skippedBehind > 0) metadata["resumedActions"] = skippedBehind;
        if (wasPermanent is { } permanent) metadata["wasPermanent"] = permanent;

        var actorId = ActingCaller.IdOf(User);
        await AuditLog.RecordAsync(session, tenant.Slug, "workflow.action.retried", actorId,
            User.FindFirst("Username")?.Value,
            targetType: nameof(WorkflowRun), targetId: run.Id.ToString(),
            metadata: metadata, ct: ct);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            // The run moved between the read above and this save, which in practice means the runner
            // claimed the attempt while the operator was deciding. Optimistic concurrency on
            // WorkflowRun already refuses the write, so nothing is lost; without this the refusal
            // reached the global handler as a 500 and read as a broken button rather than as the
            // guard working.
            //
            // 409 and the same wording as the running-lease check above, because from the operator's
            // side it is the same situation: somebody else got to it first.
            ThrowError("That action is running now. Wait for it to finish or for its lease to expire.", 409);
            return;
        }

        await Send.ResponseAsync(await RunResponse.FromWithTitleAsync(run, session, HttpContext, User, ct), cancellation: ct);
    }

    private static void ResetAttempt(WorkflowActionAttempt attempt)
    {
        attempt.Status = AttemptStatus.Pending;

        // A retried Wait waits again, with a deadline from now: left as it was it would be called as
        // resumed by a deadline that has already passed, and fail at once with the same reason.
        // A retried Request that waited for a callback sends again and mints a new address, which voids the
        // old one. Left as it was, the step would be called as already resumed and not send.
        // A retried Decision opens its task again with a new deadline, for the same reason.
        if (attempt.ActionType is "Wait" or "Decision"
            || attempt.Wait is { Kind: WorkflowWait.CallbackKind }) attempt.Wait = null;

        attempt.Retryable = null;
        attempt.NextAttemptAt = null;
        attempt.LeasedBy = null;
        attempt.LeaseExpiresAt = null;
    }

    /// <summary>Why this attempt of the run cannot be retried as it stands, or null when it can.</summary>
    /// <remarks>
    /// A cancelled run is refused as a whole, not only its cancelled actions. The runner starts
    /// nothing on a run that was stopped, so an attempt queued here would be cancelled again at the
    /// next claim, and the workflow behind it may be switched off or gone. A run being rolled back
    /// is refused because going forward again would redo what the rollback is undoing.
    /// </remarks>
    private static string? Refusal(WorkflowRun run, WorkflowActionAttempt attempt) =>
        run.Imported ? barakoCMS.Features.Workflows.ScheduledRunIdentity.ImportedRunRefusal
        : run.CancelledAt is not null ? "That run was cancelled, and a cancelled run is not started again."
        : attempt.Status == AttemptStatus.Succeeded ? "That action already succeeded. Retrying it would send it a second time."
        : attempt.Status == AttemptStatus.Parked
            ? "That action is waiting. It resumes when what it waits for happens or its deadline passes. Cancel the run to end the wait."
        : run.CompensationStartedAt is not null ? "That run is being rolled back, or was, so its actions are not run again."
        : attempt.Status == AttemptStatus.Running && attempt.LeaseExpiresAt > DateTimeOffset.UtcNow
            ? "That action is running now. Wait for it to finish or for its lease to expire."
        : attempt.Status == AttemptStatus.Skipped && attempt.HaltedBy is { } haltedBy
            ? $"That action was skipped because action {haltedBy} failed and is set to halt the run. "
              + "Retry that action, and this one runs after it."
        : null;
}

/// <summary>
/// Stops one run: every action that has not started is cancelled and nothing more is started.
/// </summary>
/// <remarks>
/// An action running under a live lease is left. Its request is already with the third party, so
/// it finishes and records its outcome, and the run ends after it. If it fails it is not queued
/// again. An action still marked running after its lease ran out becomes Unknown: it was claimed,
/// so it may have gone out, and Cancelled is kept for an action that never did.
///
/// The write is the same optimistic one the runner's claim makes on the run, so a cancel and a
/// claim of the same run cannot both be saved. Whichever is second is refused: the runner moves on,
/// and this answers 409 so the request can be sent again for what is left.
/// </remarks>
internal sealed class CancelRunEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<RunResponse>
{
    public override void Configure()
    {
        Post("/api/workflow-runs/{id}/cancel");
        // With authoring, not with retry. Whoever can switch a workflow off or delete it already
        // stops its runs that way, and retry is the grant that makes an action happen, which this
        // never does.
        Definition.RequireCapability(SystemCapabilities.ManageWorkflows, RunGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!RunGate.TryParseId(Route<string>("id"), out var id))
        {
            ThrowError(RunGate.BadIdMessage, 400);
            return;
        }

        var run = await session.LoadAsync<WorkflowRun>(id, ct);
        if (run is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (run.Status is not (RunStatus.Pending or RunStatus.Running or RunStatus.Parked))
        {
            ThrowError("That run has already finished, so there is nothing left to cancel.", 409);
            return;
        }

        var alreadyStopped = run.CancelledAt is not null;
        var cancelled = run.Cancel(DateTimeOffset.UtcNow);

        // A repeat while the last action is still out changes nothing, so it writes nothing and
        // records nothing, and answers with the run as it stands.
        if (alreadyStopped && cancelled == 0)
        {
            await Send.ResponseAsync(await RunResponse.FromWithTitleAsync(run, session, HttpContext, User, ct), cancellation: ct);
            return;
        }

        session.Update(run);

        var actorId = ActingCaller.IdOf(User);
        await AuditLog.RecordAsync(session, tenant.Slug, "workflow.run.cancelled", actorId,
            User.FindFirst("Username")?.Value,
            targetType: nameof(WorkflowRun), targetId: run.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["workflow"] = run.WorkflowName,
                ["cancelledActions"] = run.Actions.Count(a => a.Status == AttemptStatus.Cancelled),
                // An action left running is the one thing this could not stop, so the entry says
                // whether there was one.
                ["leftRunning"] = run.Actions.Count(a => a.Status == AttemptStatus.Running),
            }, ct: ct);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            ThrowError("The runner took an action of that run just now. Nothing was changed. Send the request again to cancel what is left.", 409);
            return;
        }

        await Send.ResponseAsync(await RunResponse.FromWithTitleAsync(run, session, HttpContext, User, ct), cancellation: ct);
    }
}

/// <summary>
/// Gives up on a run and undoes what it did: what has not started is cancelled, and each action
/// that succeeded has its compensation run, the last first.
/// </summary>
/// <remarks>
/// For a run nobody intends to finish, such as one whose halting action ended Unknown, or that
/// failed part way and has to be rolled back by hand. An action that succeeded and declares no
/// compensation is reported as not undone, and the run then reads Incomplete.
///
/// Refused while an action is in flight under a live lease, since the run cannot be undone around
/// a request that may still arrive; for a run already stopped, already rolled back, or finished
/// with every action succeeded; and for a workflow that is switched off or deleted, the same as a
/// retry, because a compensation is an action that goes out.
/// </remarks>
internal sealed class AbandonRunEndpoint(
    IDocumentSession session,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : EndpointWithoutRequest<RunResponse>
{
    public override void Configure()
    {
        Post("/api/workflow-runs/{id}/abandon");
        // With retry, not with cancel: this sends requests to third parties, which cancelling never does.
        Definition.RequireCapability(SystemCapabilities.RetryWorkflowActions, RunGate.LegacyRoles);
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!RunGate.TryParseId(Route<string>("id"), out var id))
        {
            ThrowError(RunGate.BadIdMessage, 400);
            return;
        }

        var run = await session.LoadAsync<WorkflowRun>(id, ct);
        if (run is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (Refusal(run, now) is { } refusal)
        {
            ThrowError(refusal, 409);
            return;
        }

        await barakoCMS.Features.Workflows.WorkflowDefinitionLock.TakeAsync(session, run.WorkflowDefinitionId, ct);

        var workflow = await session.LoadAsync<WorkflowDefinition>(run.WorkflowDefinitionId, ct);
        if (workflow is null)
        {
            ThrowError("The workflow that run belonged to has been deleted, so nothing of it is run again.", 409);
            return;
        }

        if (!workflow.Enabled)
        {
            ThrowError("That workflow is switched off. Switch it on first, then abandon the run.", 409);
            return;
        }

        // A running attempt whose lease ran out may have gone out, so it is Unknown and not undone.
        foreach (var attempt in run.Actions.Where(a => a.Status == AttemptStatus.Running))
        {
            attempt.Status = AttemptStatus.Unknown;
            attempt.Error = WorkflowRun.InFlightWhenStopped;
            attempt.LeasedBy = null;
            attempt.LeaseExpiresAt = null;
            attempt.CompletedAt = now;
        }

        run.AbandonedAt = now;
        var queued = run.StartCompensation(now);
        run.Recompute();
        session.Update(run);

        await RecordAsync(run, queued, ct);

        try
        {
            await session.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ConcurrencyConflict.Is(ex))
        {
            ThrowError("The runner took an action of that run just now. Nothing was changed. Send the request again.", 409);
            return;
        }

        await Send.ResponseAsync(await RunResponse.FromWithTitleAsync(run, session, HttpContext, User, ct), cancellation: ct);
    }

    /// <summary>Why the run cannot be abandoned as it stands, or null when it can.</summary>
    /// <remarks>
    /// A run that finished with every action succeeded was meant to finish, and undoing it weeks
    /// later is not what abandoning is for.
    /// </remarks>
    private static string? Refusal(WorkflowRun run, DateTimeOffset now) =>
        run.CompensationStartedAt is not null ? "That run is already being rolled back, or was."
        : run.CancelledAt is not null ? "That run was cancelled, and a cancelled run is not started again."
        : run.Status == RunStatus.Succeeded ? "That run finished and every action of it succeeded, so it is not abandoned."
        : run.Actions.Any(a => a.Status == AttemptStatus.Running && a.LeaseExpiresAt > now)
            ? "An action of that run is running now. Wait for it to finish or for its lease to expire."
        : !run.Actions.Any(a => a.Status == AttemptStatus.Succeeded)
            ? "Nothing in that run succeeded, so there is nothing to undo. Cancel it instead."
        : null;

    private Task RecordAsync(WorkflowRun run, int queued, CancellationToken ct)
    {
        var actorId = ActingCaller.IdOf(User);
        return AuditLog.RecordAsync(session, tenant.Slug, "workflow.run.abandoned", actorId,
            User.FindFirst("Username")?.Value,
            targetType: nameof(WorkflowRun), targetId: run.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["workflow"] = run.WorkflowName,
                ["compensations"] = queued,
                ["notDeclared"] = run.Actions.Count(a => a.Compensation?.Status == CompensationStatus.NotDeclared),
            }, ct: ct);
    }
}
