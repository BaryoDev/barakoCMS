using FastEndpoints;
using FluentValidation;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Enrolments.Step;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>The status to move to, such as Assessed or Enrolled.</summary>
    public string To { get; set; } = string.Empty;

    /// <summary>The date of the step. An application is cancelled without one.</summary>
    public DateOnly? On { get; set; }

    public string? Reason { get; set; }

    /// <summary>The section to seat the learner in when enrolling. Left out, the one on the enrolment is kept.</summary>
    public Guid? SectionId { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.To).Must(to => Enum.GetNames<EnrolmentStatus>().Contains(to))
            .WithMessage($"To is one of {string.Join(", ", Enum.GetNames<EnrolmentStatus>())}.");
        RuleFor(r => r.Reason).MaximumLength(500);
        RuleFor(r => r.SectionId).Must((r, section) => section is null || r.To == nameof(EnrolmentStatus.Enrolled))
            .WithMessage("A section is given only when enrolling.");
    }
}

internal sealed record Response(Guid Id, string From, string To, IReadOnlyList<Flag> Flags);
