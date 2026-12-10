using FastEndpoints;
using FluentValidation;

namespace barakoCMS.Features.Workflows.Decisions.Answer;

/// <summary>The shape of the answer. Which options exist is read from the run, not here.</summary>
internal sealed class Validator : Validator<Request>
{
    public Validator()
    {
        RuleFor(r => r.TaskId).NotEmpty().WithMessage("A task id is required.");
        RuleFor(r => r.Option)
            .Must(DecisionOptions.IsId)
            .WithMessage($"Option is an option id: 1 to {DecisionOptions.MaxIdLength} characters of a to z, 0 to 9, underscore and hyphen.");
    }
}
