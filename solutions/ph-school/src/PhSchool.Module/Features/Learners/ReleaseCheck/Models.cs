using FluentValidation;
using FastEndpoints;

namespace PhSchool.Module.Features.Learners.ReleaseCheck;

internal sealed class Request
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <remarks><c>MayWithhold</c>: No, or NotDecided when no rule for the case has been read. It is never Yes.</remarks>
internal sealed record Response(Guid LearnerId, string MayWithhold, string Reason, RuleReference Rule);
