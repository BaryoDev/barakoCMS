using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Lock;

internal sealed class Request
{
    public Guid Id { get; set; }

    public Guid TermId { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.TermId).NotEmpty();
    }
}

/// <summary>The state of the term now. <c>WithoutGrade</c> counts the learners whose grade is still held or refused in it.</summary>
internal sealed record Response(Guid ClassId, TermLockAnswer Term, int WithoutGrade);
