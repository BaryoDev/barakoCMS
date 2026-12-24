using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Learners.Record;

internal sealed class Request
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <summary>A field the caller may not see is null.</summary>
internal sealed record Response(
    Guid Id,
    string? Lrn,
    string LastName,
    string FirstName,
    string? MiddleName,
    string? NameExtension,
    string Sex,
    DateOnly? BirthDate,
    IReadOnlyList<EnrolmentRow> Enrolments,
    string DisplayName,
    IReadOnlyList<Flag> Flags);

internal sealed record EnrolmentRow(
    Guid Id, string SchoolYear, int GradeLevel, string? Section, string Status, DateOnly? EnrolledOn, DateOnly? LeftOn);
