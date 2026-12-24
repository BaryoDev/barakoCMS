using barakoCMS.Models;
using PhSchool.Rules.Enrolments;
using PhSchool.Rules.Model;

namespace PhSchool.Module.ContentTypes;

/// <summary>One step of <see cref="EnrolmentTransitions"/> as a transition of the content type.</summary>
/// <remarks>
/// Each asks for at least one field. Core runs hooks only on a transition that carries data, and the
/// hook is what holds a step to the rules.
/// </remarks>
public sealed record EnrolmentMove(string Name, EnrolmentStatus From, EnrolmentStatus To, string? DateField, bool NeedsReason)
{
    internal StateTransition ToTransition() => new()
    {
        Name = Name,
        From = From.ToString(),
        To = To.ToString(),
        RequiredFields = [.. new[] { DateField, NeedsReason ? "LeaveReason" : null }.OfType<string>()],
        OptionalFields = To == EnrolmentStatus.Enrolled ? ["Section"] : [],
    };
}

public static class EnrolmentMoves
{
    public static readonly IReadOnlyList<EnrolmentMove> All = [.. EnrolmentTransitions.All.Select(ToMove)];

    /// <summary>
    /// Takes back a completion made by mistake. It is no step of the rules, so it has its own endpoint and is not
    /// among <see cref="All"/>.
    /// </summary>
    public const string UndoCompletion = "UndoCompletion";

    /// <summary>Why a completion was taken back.</summary>
    public const string UndoReason = "UndoReason";

    internal static StateTransition ToUndoCompletion() => new()
    {
        Name = UndoCompletion,
        From = nameof(EnrolmentStatus.Completed),
        To = nameof(EnrolmentStatus.Enrolled),
        RequiredFields = [UndoReason],
    };

    public static EnrolmentMove? Find(EnrolmentStatus from, EnrolmentStatus to) => All.FirstOrDefault(m => m.From == from && m.To == to);

    private static EnrolmentMove ToMove(EnrolmentTransition step)
    {
        var (name, date) = (step.From, step.To) switch
        {
            (_, EnrolmentStatus.Assessed) => ("Assess", "AssessedOn"),
            (_, EnrolmentStatus.Enrolled) => ("Enrol", "EnrolledOn"),
            (_, EnrolmentStatus.Completed) => ("Complete", "CompletedOn"),
            (_, EnrolmentStatus.TransferredOut) => ("TransferOut", "LeftOn"),
            (_, EnrolmentStatus.Dropped) => ("Drop", "LeftOn"),
            (EnrolmentStatus.Enrolled, EnrolmentStatus.Cancelled) => ("CancelEnrolment", "LeftOn"),
            (EnrolmentStatus.Assessed, EnrolmentStatus.Cancelled) => ("CancelAssessment", null),
            (EnrolmentStatus.Applied, EnrolmentStatus.Cancelled) => ("CancelApplication", (string?)null),
            _ => throw new InvalidOperationException($"The step from {step.From} to {step.To} has no transition name."),
        };
        return new EnrolmentMove(name, step.From, step.To, date, step.Needs.HasFlag(StepNeeds.Reason));
    }
}
