using System.Globalization;
using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Microsoft.Extensions.Logging;

namespace barakoCMS.Features.Workflows.Decisions;

/// <summary>
/// The task entry a Decision step makes and the state it keeps there.
/// </summary>
/// <remarks>
/// The entry is for people to look at. What decides who may answer and which options exist is on the
/// run's attempt and its wait, so editing the entry changes none of it. The state here follows the
/// run: it is written after the run's own write and repeated by the resumed step, so a write that
/// failed heals, and a failure to write it never fails a step or an answer.
/// </remarks>
internal static class DecisionTasks
{
    /// <summary>The kind of the wait, and the type of the step.</summary>
    public const string Kind = "Decision";

    public const string StateField = "DecisionState";
    public const string OptionsField = "Options";
    public const string AssigneeField = "Assignee";
    public const string DeadlineField = "Deadline";
    public const string AnswerField = "Answer";
    public const string AnsweredByField = "AnsweredBy";
    public const string AnsweredAtField = "AnsweredAt";

    public const string Open = "Open";
    public const string Answered = "Answered";
    public const string TimedOut = "TimedOut";
    public const string Cancelled = "Cancelled";

    /// <summary>The option the answer chose, on the wait.</summary>
    public const string OptionKey = "option";

    /// <summary>The user who answered, on the wait. Never served.</summary>
    public const string ByKey = "by";

    /// <summary>The keys the step adds itself to the task, which a user's create rule is not asked about.</summary>
    public static readonly HashSet<string> ServerKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "SourceContentId", "SourceContentType", StateField, OptionsField, AssigneeField, DeadlineField,
    };

    /// <summary>The key the wait is found by: the task id, with no hyphens.</summary>
    public static string KeyOf(Guid taskId) => taskId.ToString("N");

    public static bool TryTaskId(string? key, out Guid taskId) =>
        Guid.TryParseExact(key, "N", out taskId);

    public static string StateOf(barakoCMS.Models.Content task) =>
        task.Data.TryGetValue(StateField, out var state) ? state?.ToString() ?? string.Empty : string.Empty;

    public static string TitleOf(barakoCMS.Models.Content task) =>
        task.Data.TryGetValue("Title", out var title) ? title?.ToString() ?? string.Empty : string.Empty;

    /// <summary>
    /// Sets the state on the entry and, for an answer, who answered and what. Nothing is written when
    /// the entry already says so. Returns false when the write did not happen, which is logged.
    /// </summary>
    /// <remarks>
    /// The write is made from the entry as it is after the type's lock is taken, not from the copy
    /// the caller loaded: a field change that finished in between has rewritten the task's fields, and
    /// the caller's copy holds their old shape. A failure to take the lock is a write that did not
    /// happen, like any other, so the lock is taken here and not in every caller.
    /// </remarks>
    public static async Task<bool> MarkAsync(
        IContentWriter writer, IDocumentSession session, ILogger logger, barakoCMS.Models.Content task, string state,
        Guid by, string? answer, DateTimeOffset? deadline, CancellationToken ct)
    {
        if (!Differs(task, state, answer, deadline)) return true;

        try
        {
            await barakoCMS.Infrastructure.Jobs.FieldChanges.LockTypeSharedAsync(session, task.ContentType, ct);
            if (await session.LoadAsync<barakoCMS.Models.Content>(task.Id, ct) is not { } current)
            {
                logger.LogWarning("The decision task {TaskId} is gone, so it could not be marked {State}. The run holds the answer.", task.Id, state);
                return false;
            }

            if (!Differs(current, state, answer, deadline)) return true;

            var data = new Dictionary<string, object>(current.Data) { [StateField] = state };
            if (answer is not null)
            {
                data[AnswerField] = answer;
                data[AnsweredByField] = by.ToString();
                data[AnsweredAtField] = Stamp(DateTimeOffset.UtcNow);
            }
            else if (state == Open)
            {
                data.Remove(AnswerField);
                data.Remove(AnsweredByField);
                data.Remove(AnsweredAtField);
            }

            if (deadline is { } at) data[DeadlineField] = Stamp(at);

            await writer.AppendAsync(current, new barakoCMS.Events.ContentUpdated(current.Id, data, by, current.SearchText, DateTime.UtcNow), ct);
            await session.SaveChangesAsync(ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The decision task {TaskId} could not be marked {State}. The run holds the answer.", task.Id, state);
            return false;
        }
    }

    /// <summary>Whether the entry's state, answer or deadline is other than what is asked for.</summary>
    private static bool Differs(barakoCMS.Models.Content task, string state, string? answer, DateTimeOffset? deadline) =>
        !string.Equals(StateOf(task), state, StringComparison.Ordinal)
        || (answer is not null && !string.Equals(task.Data.GetValueOrDefault(AnswerField)?.ToString(), answer, StringComparison.Ordinal))
        || (deadline is not null && !string.Equals(task.Data.GetValueOrDefault(DeadlineField)?.ToString(), Stamp(deadline.Value), StringComparison.Ordinal));

    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

    /// <summary>The data a new task entry starts with, beside what CreateTask writes.</summary>
    public static void Describe(Dictionary<string, object> data, IEnumerable<DecisionOption> options, string assigneeDisplay, DateTimeOffset deadline)
    {
        data[StateField] = Open;
        data[OptionsField] = DecisionOptions.Serialize(options);
        data[AssigneeField] = assigneeDisplay;
        data[DeadlineField] = Stamp(deadline);
    }
}
