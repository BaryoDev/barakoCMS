using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Learners.Health;

internal sealed class Request
{
    public Guid Id { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <summary>Sensitive personal data about a child.</summary>
internal sealed record Response(Guid LearnerId, IReadOnlyList<Measuring> Measurings);

internal sealed record Measuring(Guid Id, Guid EnrolmentId, string SchoolYear, DateOnly MeasuredOn, decimal WeightKg, decimal HeightCm, string? Remarks);
