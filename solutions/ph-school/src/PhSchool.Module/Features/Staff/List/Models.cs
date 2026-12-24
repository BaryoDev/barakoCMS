using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Staff.List;

internal sealed class Request : PaginatedRequest
{
    /// <summary>Only these people, also who has left. An id of nobody here is left out of the answer.</summary>
    public List<Guid> Ids { get; set; } = [];
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Ids).Must(i => i.Count <= PaginatedRequest.MaxPageSize)
        .WithMessage($"Ask for at most {PaginatedRequest.MaxPageSize} people at a time.");
}

/// <summary>
/// Somebody who works or worked here. <c>Roles</c> are the names of what they hold in this school, and
/// <c>WorksHere</c> is false for one who has left or is suspended.
/// </summary>
internal sealed record StaffMember(Guid UserId, string DisplayName, IReadOnlyList<string> Roles, bool WorksHere);
