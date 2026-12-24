using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Records;

internal sealed class Request
{
    public Guid Id { get; set; }

    /// <summary>One term. Left out, every term of the school year is answered.</summary>
    [QueryParam]
    public Guid? TermId { get; set; }
}

internal sealed class RequestValidator : Validator<Request>
{
    public RequestValidator() => RuleFor(r => r.Id).NotEmpty();
}

/// <remarks>
/// <para>What was entered, with the id of each entry. The grades it makes are the answer of <c>GET /api/schools/classes/{id}/grades</c>.</para>
/// <para>A list is null when the caller's role may not read that kind of entry, and empty when there is none. A value inside is null when the role may not read that field.</para>
/// <para><c>Cleared</c> and <c>Cancelled</c>: It counts for nothing. A new value is an update of the same entry.</para>
/// <para><c>YearEndRatings</c>: Those of the whole year, also when one term is asked about.</para>
/// </remarks>
internal sealed record Response(
    Guid ClassId, IReadOnlyList<ItemRow>? Items, IReadOnlyList<ScoreRow>? Scores, IReadOnlyList<ExcuseRow>? Excuses, IReadOnlyList<RatingRow>? Ratings,
    IReadOnlyList<YearEndRatingRow>? YearEndRatings);

internal sealed record ItemRow(Guid Id, Guid TermId, string? Component, string? Title, decimal? HighestPossibleScore, DateOnly? GivenOn);

internal sealed record ScoreRow(Guid Id, Guid ItemId, Guid EnrolmentId, decimal? Points, bool Cleared);

internal sealed record ExcuseRow(Guid Id, Guid ItemId, Guid EnrolmentId, string? Reason, Guid? ApprovedBy, bool Cancelled);

internal sealed record RatingRow(Guid Id, Guid TermId, Guid EnrolmentId, string? Code, string? Narrative, bool Cleared);

internal sealed record YearEndRatingRow(Guid Id, Guid EnrolmentId, string? Code, bool Cleared);
