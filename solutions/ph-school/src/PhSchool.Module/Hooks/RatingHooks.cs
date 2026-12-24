using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>What a descriptive rating is held to. The rules say which grade levels have one and which codes there are.</summary>
internal abstract class RatingHook(IDocumentSession session) : GradeHook(session)
{
    protected GradeSheets Sheets { get; } = new(session);

    protected static bool Teaches(EntryReader taught, IContentHookContext context) => taught.RequiredReference("Teacher") == context.UserId;

    protected async Task<IReadOnlyList<string>> CodeProblemsAsync(
        IContentHookContext context, EntryReader taught, Func<string, DescriptiveRecord> record, EntryReader entry, CancellationToken ct)
    {
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var year = await FollowAsync(context, section, "SchoolYear", SchoolTypes.SchoolYear, ct);
        var (policy, _) = await Sheets.PolicyAsync(year.EntryId, new(year.RequiredInt("StartYear")), section.RequiredGradeLevel("GradeLevel"), ct);
        return policy.IsGiven ? KeyStageOne.Problems(policy.Value, record(entry.RequiredText("Code"))) : policy.Reasons;
    }
}

internal sealed class LearningRatingHook(IDocumentSession session) : RatingHook(session)
{
    private readonly MovedLearners _moved = new(session);

    public override string ContentType => SchoolTypes.LearningRating;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await HoldClassAsync(context, entry, ct);
        if (!Teaches(taught, context))
        {
            return [NotYourClass];
        }

        var brought = await _moved.BroughtProblemAsync(
            taught, await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct), entry.RequiredReference("Term"), ct);
        return
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Term", "Enrolment"), .. await TermProblemsAsync(context, taught, entry, ct),
            .. await SeatProblemsAsync(context, taught, entry, ct), .. brought is null ? [] : new[] { brought },
            .. await CodeProblemsAsync(context, taught, code => new DescriptiveRecord("The learning area", [code]), entry, ct),
        ];
    }
}

/// <summary>It goes by the last term of the year: with that one locked, it does not change.</summary>
internal sealed class YearEndRatingHook(IDocumentSession session) : RatingHook(session)
{
    public override string ContentType => SchoolTypes.YearEndRating;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await HoldClassAsync(context, entry, ct);
        if (!Teaches(taught, context))
        {
            return [NotYourClass];
        }

        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Enrolment"), .. await SeatProblemsAsync(context, taught, entry, ct),
            .. await CodeProblemsAsync(context, taught, code => new DescriptiveRecord("The learning area", [], code), entry, ct),
        ];
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var last = (await Sheets.TermsAsync(section.RequiredReference("SchoolYear"), ct)).LastOrDefault();
        if (last is not null && (await TermStates.OfAsync(Entries, taught.EntryId, last.Id, ct)).Locked)
        {
            errors.Add(TermIsLocked);
        }

        return errors;
    }
}
