using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Learners.Names;

internal sealed class Request
{
    public const int Most = 100;

    /// <summary>Learners or enrolments, at most 100. Records such as a grant or a billing line hold one of the two.</summary>
    [QueryParam]
    public Guid[] Ids { get; set; } = [];
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() =>
        RuleFor(r => r.Ids).Must(i => i is { Length: > 0 and <= Request.Most }).WithMessage($"Ask for 1 to {Request.Most} ids.");
}

/// <summary>One for each id that is a learner or an enrolment the caller may read.</summary>
internal sealed record NamedLearner(Guid Id, string DisplayName);
