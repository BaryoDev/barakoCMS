using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.ReportCards.Issue;

internal sealed class Request
{
    /// <summary>The enrolment.</summary>
    public Guid Id { get; set; }

    /// <summary>The last term on the card.</summary>
    public int ThroughTerm { get; set; }

    /// <summary>Printed on the card.</summary>
    public string? Comment { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.ThroughTerm).InclusiveBetween(1, 12);
        RuleFor(r => r.Comment).MaximumLength(500);
    }
}

/// <remarks>
/// <para><c>File</c>: Where the Excel file of this card is.</para>
/// <para><c>ForStaff</c>: What somebody should look at. It stopped nothing.</para>
/// <para><c>Release</c>: What the rules say about an unpaid account, or null when the account cannot be read. The card was issued whatever it says.</para>
/// </remarks>
internal sealed record Response(
    Guid Id, Guid EnrolmentId, int ThroughTerm, int Version, Guid By, string At, string File, CardAnswer Card, IReadOnlyList<string> ForStaff,
    Learners.ReleaseCheck.Response? Release);
