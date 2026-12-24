using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>What a descriptive rating is held to. The rules say which grade levels have one and which codes there are.</summary>
internal abstract class RatingHook(IDocumentSession session) : GradeHook(session)
{
    protected GradeSheets Sheets { get; } = new(session);

    protected MovedLearners Away { get; } = new(session);

    /// <summary>The class and the enrolment, held so that no term of either is locked beside this write.</summary>
    protected async Task<(EntryReader Taught, EntryReader Enrolment)> HoldAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        await Away.HoldForAsync(await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct), [enrolment], ct);
        return (await HoldClassAsync(context, entry, ct), enrolment);
    }

    protected static IEnumerable<string> Said(string? problem) => problem is null ? [] : [problem];

    protected static bool Teaches(EntryReader taught, IContentHookContext context) => taught.RequiredReference("Teacher") == context.UserId;

    protected async Task<IReadOnlyList<string>> CodeProblemsAsync(
        IContentHookContext context, EntryReader taught, Func<string, DescriptiveRecord> record, EntryReader entry, CancellationToken ct)
    {
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var year = await FollowAsync(context, section, "SchoolYear", SchoolTypes.SchoolYear, ct);
        var (policy, _, _) = await Sheets.PolicyAsync(year.EntryId, new(year.RequiredInt("StartYear")), section.RequiredGradeLevel("GradeLevel"), ct);
        return policy.IsGiven ? KeyStageOne.Problems(policy.Value, record(entry.RequiredText("Code"))) : policy.Reasons;
    }
}

internal sealed class LearningRatingHook(IDocumentSession session, TimeProvider clock) : RatingHook(session)
{
    public override string ContentType => SchoolTypes.LearningRating;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var (taught, enrolment) = await HoldAsync(context, entry, ct);
        if (!Teaches(taught, context))
        {
            return [NotYourClass];
        }

        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Term", "Enrolment"), .. await TermProblemsAsync(context, taught, entry, ct),
            .. Clearing.Apply(context, entry, clock.Now(), "Code", "Narrative"),
        ];
        if (Clearing.IsCleared(entry))
        {
            return [.. errors, .. Said(await Away.LockedProblemAsync(taught, enrolment, entry.RequiredReference("Term"), ct))];
        }

        return
        [
            .. errors, .. await SeatProblemsAsync(context, taught, entry, ct), .. await TaughtProblemsAsync(context, taught, entry, ct),
            .. Said(await Away.BroughtProblemAsync(taught, enrolment, entry.RequiredReference("Term"), ct)),
            .. await CodeProblemsAsync(context, taught, code => new DescriptiveRecord("The learning area", [code]), entry, ct),
        ];
    }
}

/// <summary>It goes by the last term of the year: with that one locked, it does not change.</summary>
internal sealed class YearEndRatingHook(IDocumentSession session, TimeProvider clock) : RatingHook(session)
{
    public override string ContentType => SchoolTypes.YearEndRating;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var (taught, enrolment) = await HoldAsync(context, entry, ct);
        if (!Teaches(taught, context))
        {
            return [NotYourClass];
        }

        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Enrolment"), .. Clearing.Apply(context, entry, clock.Now(), "Code"),
        ];
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var last = (await Sheets.TermsAsync(section.RequiredReference("SchoolYear"), ct)).LastOrDefault();
        if (last is not null && (await TermStates.OfAsync(Entries, taught.EntryId, last.Id, ct)).Locked)
        {
            errors.Add(TermIsLocked);
        }

        if (Clearing.IsCleared(entry))
        {
            return [.. errors, .. last is null ? [] : Said(await Away.LockedProblemAsync(taught, enrolment, last.Id, ct))];
        }

        return
        [
            .. errors, .. await SeatProblemsAsync(context, taught, entry, ct),
            .. await CodeProblemsAsync(context, taught, code => new DescriptiveRecord("The learning area", [], code), entry, ct),
        ];
    }
}
