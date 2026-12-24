using FastEndpoints;
using FluentValidation;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Features.Learners.Record;

internal sealed class Request
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <summary>A field the caller may not see is null. One that cannot be read is null or empty as well, and <c>NotReadable</c> names it.</summary>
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
    IReadOnlyList<Flag> Flags,
    IReadOnlyList<NotReadable> NotReadable);

internal sealed record EnrolmentRow(
    Guid Id, string SchoolYear, int GradeLevel, string? Section, string Status, DateOnly? EnrolledOn, DateOnly? LeftOn)
{
    public static EnrolmentRow From(Enrolment e, Section? section) => new(
        Guid.Parse(e.Id), e.SchoolYear.ToString(), e.GradeLevel.Value, section?.Name, e.Status.ToString(), e.EnrolledOn, e.LeftOn);
}
