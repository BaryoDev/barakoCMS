using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Sections.Attendance;

internal sealed class Request
{
    public const int MostDays = 62;

    public Guid Id { get; set; }

    [QueryParam]
    public DateOnly? From { get; set; }

    /// <summary>The last day, which is answered too.</summary>
    [QueryParam]
    public DateOnly? To { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.From).NotNull().WithMessage("Say the first day, such as from=2027-07-01.");
        RuleFor(r => r.To).NotNull().WithMessage("Say the last day, such as to=2027-07-31.");
        RuleFor(r => r.To)
            .GreaterThanOrEqualTo(r => r.From).WithMessage("The last day is before the first.")
            .Must((r, to) => to!.Value.DayNumber - r.From!.Value.DayNumber < Request.MostDays).WithMessage($"Ask for at most {Request.MostDays} days at a time.")
            .When(r => r.From is not null && r.To is not null);
    }
}

internal sealed record Response(IReadOnlyList<SectionMark> Marks);

/// <remarks>
/// <para><c>Mark</c>: One of <c>present</c>, <c>absent</c> and <c>late</c>. It and <c>Remarks</c> are null for a role that may not read them.</para>
/// <para><c>Cleared</c>: The mark was taken back and counts for nothing. A new mark for that day is an update of this entry.</para>
/// </remarks>
internal sealed record SectionMark(Guid Id, Guid EnrolmentId, DateOnly Day, string? Mark, string? Remarks, bool Cleared);
