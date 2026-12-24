using System.Text.Json;
using barakoCMS.Infrastructure;
using barakoCMS.Infrastructure.Connectors;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using Marten;

namespace barakoCMS.Features.Workflows;

/// <summary>
/// A wait trigger core ships: an outside job to finish. <c>Until</c> is <c>Poll</c>, <c>Request</c> names a
/// stored GET request, and core sends it once every <c>Interval</c> until the value at <c>Status</c> in the
/// answer is one of <c>Done</c> or <c>Failed</c>.
/// </summary>
/// <remarks>
/// <para>
/// The call goes the way a Request step's does: the stored definition, the connector's credential and allowed
/// hosts, and the outbound address guard. The step holds no URL, header or secret of its own, and nothing in an
/// answer is followed. Only GET is sent, checked when the workflow is saved and again before every call, since
/// the request can be edited while runs are waiting on it.
/// </para>
/// <para>
/// The answer's status code decides first: anything that is not 2xx is a bad poll. The request's own success
/// rule is not asked, so a job that reports its failure in a 200 is read as a failed job and not as a bad
/// poll. The outputs are read once the state is a done one.
/// </para>
/// <para>
/// Nothing here is stored or logged: the reasons are fixed words, the request's slug, the state as the workflow
/// spells it and a status code.
/// </para>
/// </remarks>
internal sealed class PollWaitTrigger(
    IQuerySession session, IRequestComposer? composer = null, IConnectorSender? sender = null) : IWorkflowWaitTrigger
{
    public const string KindName = "Poll";

    public const string RequestParameter = "Request";
    public const string JobParameter = "Job";
    public const string IntervalParameter = "Interval";
    public const string StatusParameter = "Status";
    public const string DoneParameter = "Done";
    public const string FailedParameter = "Failed";
    public const string PendingParameter = "Pending";

    /// <summary>The most values <c>Done</c>, <c>Failed</c> or <c>Pending</c> lists.</summary>
    internal const int MaxStates = 10;

    /// <summary>The most characters one of those values holds.</summary>
    internal const int MaxStateLength = 64;

    /// <summary>The most characters a job holds.</summary>
    internal const int MaxJobLength = 200;

    private const string JobPunctuation = "_-.:=~+";

    private const string BadJob =
        "Job is not a value a poll sends: 1 to 200 characters, letters, digits and _ - . : = ~ +, and not . or .. alone.";

    // A run holds this, so it names no field and no value.
    private const string JobNotSent =
        "Job reads something this poll may not send for this entry: a field the connector is not granted, or more than a plain placeholder.";

    public string Kind => KindName;

    /// <summary>Whether this step is a Wait that polls, read as the step itself reads <c>Until</c>.</summary>
    internal static bool IsPoll(WorkflowAction action) =>
        action.Type == "Wait"
        && string.Equals(action.Parameters?.GetValueOrDefault(Actions.WaitAction.UntilParameter)?.Trim(), KindName, StringComparison.Ordinal);

    public IReadOnlyList<string> Validate(IReadOnlyDictionary<string, string> parameters) => Check(parameters);

    /// <summary>The refusals for these parameters, which need no session. Each names its bound and echoes no value.</summary>
    internal static IReadOnlyList<string> Check(IReadOnlyDictionary<string, string> parameters)
    {
        var errors = new List<string>();

        var slug = WaitTargets.Get(parameters, RequestParameter)?.Trim();
        if (string.IsNullOrEmpty(slug))
        {
            errors.Add($"{RequestParameter} is required: the slug of the stored GET request to poll with.");
        }
        else if (!Slugs.IsValid(slug))
        {
            errors.Add($"{RequestParameter} must be the slug of a stored request, written out. A placeholder or a URL is not read.");
        }

        CheckInterval(parameters, errors);

        var status = WaitTargets.Get(parameters, StatusParameter)?.Trim();
        if (string.IsNullOrEmpty(status))
        {
            errors.Add($"{StatusParameter} is required: where in the answer the job's state is, such as $.state.");
        }
        else if (!OutputPath.TryParse(status, out _, out _))
        {
            errors.Add($"{StatusParameter} must be a path such as $.state or $.items[0].state.");
        }

        CheckStates(parameters, errors);

        return errors;
    }

    private static void CheckInterval(IReadOnlyDictionary<string, string> parameters, List<string> errors)
    {
        if (!TryParseInterval(WaitTargets.Get(parameters, IntervalParameter), out var every))
        {
            errors.Add($"{IntervalParameter} is required: a whole number and m, h or d, from 1m to 24h, such as 5m.");
            return;
        }

        // A timeout that does not parse is the step's own refusal, so only the interval's bounds are read then.
        var timed = WorkflowWaitLimits.TryParseTimeout(WaitTargets.Get(parameters, Actions.WaitAction.TimeoutParameter), out var timeout, out _);

        if (WorkflowWaitLimits.PollProblem(every, timed ? timeout : TimeSpan.Zero) is { } problem)
        {
            errors.Add(problem);
        }
        else if (timed && every > timeout)
        {
            errors.Add($"{IntervalParameter} must not be longer than Timeout.");
        }
    }

    private static void CheckStates(IReadOnlyDictionary<string, string> parameters, List<string> errors)
    {
        var done = States(parameters, DoneParameter);
        var failed = States(parameters, FailedParameter);
        var pending = WaitTargets.Get(parameters, PendingParameter);

        if (done is null)
        {
            errors.Add(ListRule(DoneParameter));
        }

        if (failed is null)
        {
            errors.Add(ListRule(FailedParameter));
        }

        if (pending is not null && States(parameters, PendingParameter) is null)
        {
            errors.Add(ListRule(PendingParameter));
        }

        if (done is not null && failed is not null && done.Intersect(failed, StringComparer.OrdinalIgnoreCase).Any())
        {
            errors.Add($"A value may not be in both {DoneParameter} and {FailedParameter}.");
        }
    }

    private static string ListRule(string name) =>
        $"{name} must be a JSON list of 1 to {MaxStates} values written out, each at most {MaxStateLength} characters, such as [\"done\"].";

    /// <summary>The values of one list, or null when it is missing or not as <see cref="ListRule"/> says.</summary>
    private static List<string>? States(IReadOnlyDictionary<string, string> parameters, string name)
    {
        var text = WaitTargets.Get(parameters, name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            var values = JsonSerializer.Deserialize<List<string?>>(text);
            return values is { Count: > 0 and <= MaxStates } && values.All(IsState) ? values.OfType<string>().ToList() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsState(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaxStateLength && !value.Contains("{{", StringComparison.Ordinal);

    private static bool TryParseInterval(string? text, out TimeSpan every)
    {
        every = default;
        var trimmed = text?.Trim();
        return trimmed is { Length: > 0 } && trimmed[0] is not ('+' or '-') && ScheduleOffset.TryParse(trimmed, out every);
    }

    /// <summary>Whether this parameter of a step is a poll's <c>Job</c>, which the step reads itself.</summary>
    internal static bool IsJobParameter(string? actionType, string parameter) =>
        actionType == "Wait" && parameter.Equals(JobParameter, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The step's Job with each <c>{{actions.N.name}}</c> taken out, so what an earlier step produced is never
    /// read as a placeholder, and where to put each one back.
    /// </summary>
    internal static (string Template, OutputSlots Slots) WithoutReferences(string job)
    {
        var (masked, slots) = ActionOutputs.Mask("Wait", new Dictionary<string, string> { [JobParameter] = job });
        return (masked[JobParameter], slots);
    }

    /// <summary>Why the step cannot begin yet: Job reads an output no earlier step has kept. Null when it can.</summary>
    internal static string? MissingOutput(WorkflowContext context)
    {
        if (WaitTargets.Get(context.Parameters, JobParameter) is not { } job)
        {
            return null;
        }

        var (template, slots) = WithoutReferences(job);
        return ActionOutputs.Substitute("Wait", new() { [JobParameter] = template }, slots, context.Outputs);
    }

    /// <summary>
    /// The job this step asks about for this entry, or why none is sent. The template is judged and rendered
    /// under the grants and the content type as they stand now, and the earlier outputs are put in after, so
    /// nothing in one is read. A step with no <c>Job</c> at all is fine: its request may ask about nothing in
    /// particular.
    /// </summary>
    private async Task<(PollJobValue Job, string? Problem)> JobAsync(
        WorkflowContext context, Connector connector, CancellationToken ct)
    {
        if (WaitTargets.Get(context.Parameters, JobParameter) is not { } written)
        {
            return (PollJobValue.None, null);
        }

        var (template, slots) = WithoutReferences(written);
        var read = await ((IPollRequestComposer)composer!).ReadJobAsync(connector, context.Content, template, ct);
        if (read is null)
        {
            return (PollJobValue.None, JobNotSent);
        }

        var filled = new Dictionary<string, string> { [JobParameter] = read.Value };
        var missing = ActionOutputs.Substitute("Wait", filled, slots, context.Outputs);
        var job = filled[JobParameter];

        return missing is null && IsJob(job) ? (read with { Value = job }, null) : (PollJobValue.None, missing ?? BadJob);
    }

    // The set a provider's job id is written in. Nothing that ends a path, a query, a header or a JSON string.
    private static bool IsJob(string job) =>
        job.Length is > 0 and <= MaxJobLength
        && job is not ("." or "..")
        && job.All(c => char.IsAsciiLetterOrDigit(c) || JobPunctuation.Contains(c, StringComparison.Ordinal));

    /// <summary>
    /// Why a poll may not send this request, or null. Asked when the workflow is saved, when the step begins
    /// and before every call.
    /// </summary>
    internal static string? DefinitionProblem(string slug, RequestDefinition definition)
    {
        if (!string.Equals(definition.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return $"Request '{slug}' is not a GET request, so a poll does not send it.";
        }

        return definition.Outputs?.Keys.Any(name => name is Actions.WaitAction.ResultOutput or PollStatusRead.Name) == true
            ? $"Request '{slug}' declares an output named {Actions.WaitAction.ResultOutput} or {PollStatusRead.Name}, which a polling step sets itself."
            : null;
    }

    public async Task<WorkflowWaitTarget> OpenAsync(WorkflowContext context, CancellationToken ct)
    {
        var parameters = context.Parameters;

        // The save checked these, and an import or a seeded workflow was never saved.
        if (Check(parameters).FirstOrDefault() is { } refused)
        {
            return WorkflowWaitTarget.Refused(refused);
        }

        var slug = parameters[RequestParameter].Trim();
        var (_, connector, problem) = await LoadAsync(slug, ct);
        if (problem is null)
        {
            (_, problem) = await JobAsync(context, connector!, ct);
        }

        if (problem is not null)
        {
            return WorkflowWaitTarget.Refused(problem);
        }

        TryParseInterval(parameters[IntervalParameter], out var every);
        return WorkflowWaitTarget.Of(slug, $"an outside job to finish, polled through request '{slug}' {Every(every)}")
            with { PollEvery = every };
    }

    private static string Every(TimeSpan span)
    {
        var (count, unit) = span.TotalMinutes % 60 == 0 ? (span.TotalHours, "hour") : (span.TotalMinutes, "minute");
        return count == 1 ? $"every {unit}" : $"every {count:0} {unit}s";
    }

    public async Task<WorkflowPollResult> PollAsync(WorkflowContext context, WorkflowWait wait, CancellationToken ct)
    {
        var parameters = context.Parameters;
        if (Check(parameters).FirstOrDefault() is { } refused)
        {
            return WorkflowPollResult.Failed(refused);
        }

        var slug = wait.Key;
        var job = PollJobValue.None;
        var (definition, connector, problem) = await LoadAsync(slug, ct);
        if (problem is null)
        {
            (job, problem) = await JobAsync(context, connector!, ct);
        }

        if (problem is not null)
        {
            return WorkflowPollResult.Failed(problem);
        }

        var composed = await ((IPollRequestComposer)composer!).ComposePollAsync(
            definition!, connector!, context.Content, job, ct);
        if (!composed.Ok)
        {
            // A refusal can quote the path it built, query and all, so only the fixed one is repeated.
            return WorkflowPollResult.Failed(composed.Refusal == RequestComposer.NoJobRefusal
                ? composed.Refusal
                : $"Request '{slug}' could not be composed for this entry. Its dry run with ?poll=true shows why.");
        }

        var done = States(parameters, DoneParameter)!;
        var state = new PollStatusRead(
            parameters[StatusParameter].Trim(), value => done.Contains(value, StringComparer.OrdinalIgnoreCase));
        var declared = ResponseCapture.From(definition!)
            ?? new ResponseCapture(new Dictionary<string, string>(), definition!.MissingOutput, RequestDefinition.DefaultMaxOutputLength);
        var capture = declared with { Status = state };
        var delivery = ConnectorDeliveryContext.From(slug, parameters) with { Capture = capture, Polled = true };

        var result = await ((IConnectorDeliverySender)sender!).SendAsync(
            connector!, composed, SuccessRule.TwoHundredRange, null, delivery, ct);

        return Judge(slug, parameters, capture, result);
    }

    private static WorkflowPollResult Judge(
        string slug, IReadOnlyDictionary<string, string> parameters, ResponseCapture capture, ConnectorCallResult result)
    {
        if (result.StatusCode is not { } status)
        {
            // A request that never left is not a service that did not answer.
            return WorkflowPollResult.Bad(result.NotSent ? WorkflowPollOutcome.Unknown : WorkflowPollOutcome.TimedOut);
        }

        if (status is < 200 or > 299)
        {
            return WorkflowPollResult.Bad(WorkflowPollOutcome.BadStatus, status);
        }

        if (capture.Status!.Unread is { } unread)
        {
            return WorkflowPollResult.Bad(unread, status);
        }

        if (result.OutputsFailed)
        {
            return WorkflowPollResult.Failed($"Request '{slug}': {result.Error}", status);
        }

        if (!result.Succeeded || result.Outputs?.GetValueOrDefault(PollStatusRead.Name) is not { } state)
        {
            return WorkflowPollResult.Bad(WorkflowPollOutcome.Unknown, status);
        }

        // What is kept or said of a final state is the workflow's spelling of it, never the answer's.
        if (Find(States(parameters, DoneParameter), state) is { } done)
        {
            return Finished(slug, capture, result.Outputs, done, status);
        }

        if (Find(States(parameters, FailedParameter), state) is { } failed)
        {
            return WorkflowPollResult.Failed($"The job reported a failed state: '{failed}'.", status);
        }

        var pending = States(parameters, PendingParameter);
        return pending is null || Find(pending, state) is not null
            ? WorkflowPollResult.Waiting(status)
            : WorkflowPollResult.Bad(WorkflowPollOutcome.NoStatus, status);
    }

    private static string? Find(List<string>? states, string state) =>
        states?.FirstOrDefault(value => string.Equals(value, state, StringComparison.OrdinalIgnoreCase));

    private static WorkflowPollResult Finished(
        string slug, ResponseCapture capture, IReadOnlyDictionary<string, string> read, string done, int status)
    {
        if (!capture.Paths.Keys.All(read.ContainsKey))
        {
            return WorkflowPollResult.Failed(
                $"Request '{slug}' keeps outputs from the response, and the sender did not return all of them.", status);
        }

        var outputs = capture.Paths.Keys.ToDictionary(name => name, name => read[name], StringComparer.Ordinal);
        outputs[PollStatusRead.Name] = done;

        return WorkflowPollResult.Done(outputs, status);
    }

    /// <summary>The request and its connector as they stand now, or why a poll cannot be made with them.</summary>
    private async Task<(RequestDefinition? Definition, Connector? Connector, string? Problem)> LoadAsync(
        string slug, CancellationToken ct)
    {
        if (composer is not IPollRequestComposer || sender is not IConnectorDeliverySender)
        {
            return (null, null, "The request composer or connector sender in use cannot poll.");
        }

        var definition = await session.Query<RequestDefinition>().Live().FirstOrDefaultAsync(r => r.Slug == slug, ct);
        if (definition is null)
        {
            return (null, null, $"No request definition with the slug '{slug}'.");
        }

        if (DefinitionProblem(slug, definition) is { } unfit)
        {
            return (null, null, unfit);
        }

        var connector = await session.Query<Connector>().Live().FirstOrDefaultAsync(c => c.Slug == definition.ConnectorSlug, ct);
        if (connector is null)
        {
            return (null, null, $"Request '{slug}' names connector '{definition.ConnectorSlug}', which does not exist.");
        }

        return connector.Enabled
            ? (definition, connector, null)
            : (null, null, $"Connector '{connector.Slug}' is disabled.");
    }
}
