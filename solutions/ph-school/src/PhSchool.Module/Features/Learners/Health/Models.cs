using FastEndpoints;
using FluentValidation;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Features.Learners.Health;

internal sealed class Request
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <summary>Sensitive personal data about a child. <c>NotReadable</c> names what is stored and could not be shown, which hides the measurings of an enrolment as well.</summary>
internal sealed record Response(Guid LearnerId, IReadOnlyList<Measuring> Measurings, IReadOnlyList<NotReadable> NotReadable);

internal sealed record Measuring(Guid Id, Guid EnrolmentId, string SchoolYear, DateOnly MeasuredOn, decimal WeightKg, decimal HeightCm, string? Remarks);
