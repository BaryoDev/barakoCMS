using FastEndpoints;
using FluentValidation;

namespace PhSchool.Module.Features.Classes.Scores;

internal sealed class Request
{
    public Guid Id { get; set; }

    public List<ScoreRow> Scores { get; set; } = [];
}

/// <param name="Points">What the learner got.</param>
/// <param name="Was">What the caller saw there before, or null for an empty cell. When something else is there now, nothing is saved.</param>
internal sealed record ScoreRow(Guid ItemId, Guid EnrolmentId, decimal? Points, decimal? Was);

internal sealed class RequestValidator : Validator<Request>
{
    /// <summary>One assessment for a large section, or a whole term for a small one.</summary>
    public const int MostRows = 500;

    public RequestValidator()
    {
        RuleFor(r => r.Id).NotEmpty();
        RuleFor(r => r.Scores).NotEmpty().Must(s => s is null || s.Count <= MostRows).WithMessage($"At most {MostRows} scores are saved at once.");
        RuleFor(r => r.Scores).Must(s => s.DistinctBy(x => (x.ItemId, x.EnrolmentId)).Count() == s.Count)
            .When(r => r.Scores is not null).WithMessage("One learner is given twice for the same assessment.");
        RuleForEach(r => r.Scores).ChildRules(row =>
        {
            row.RuleFor(s => s.ItemId).NotEmpty();
            row.RuleFor(s => s.EnrolmentId).NotEmpty();
            row.RuleFor(s => s.Points).NotNull().WithMessage("A score that is not known yet is left out. An excused learner has an excuse and no score.");
        });
    }
}

/// <summary>With a problem, nothing was saved and <c>Conflicts</c> tells what is there now.</summary>
internal sealed record Response(int Saved, int Unchanged, string? Problem, IReadOnlyList<Conflict> Conflicts);

/// <summary>A cell that holds something else than the caller last saw. <c>Now</c> is null when it is empty.</summary>
internal sealed record Conflict(Guid ItemId, Guid EnrolmentId, decimal? Now, decimal? Was);
