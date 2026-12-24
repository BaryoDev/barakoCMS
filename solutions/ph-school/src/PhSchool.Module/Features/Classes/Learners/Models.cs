using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Learners;

internal sealed class Request : PaginatedRequest
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

internal sealed record ClassLearner(
    Guid EnrolmentId, Guid LearnerId, string LastName, string FirstName, string? MiddleName, string? NameExtension, string Sex, string Status,
    string DisplayName);
