using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>An assessment. Only the teacher of the class writes in its record, whatever else a caller may do.</summary>
internal sealed class ClassRecordItemHook(IDocumentSession session) : GradeHook(session)
{
    // Two rows of one import are checked before either is stored.
    private readonly HashSet<(Guid Class, Guid Term, string Component)> _examsHere = [];
    private readonly IDocumentSession _session = session;

    public override string ContentType => SchoolTypes.ClassRecordItem;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await HoldClassAsync(context, entry, ct);
        if (taught.RequiredReference("Teacher") != context.UserId)
        {
            return [NotYourClass];
        }

        List<string> errors = [.. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Term"), .. await TermProblemsAsync(context, taught, entry, ct)];
        errors.AddRange(context.IsCreate ? await TaughtProblemsAsync(context, taught, entry, ct) : []);
        var component = entry.RequiredText("Component");
        if (!AssessmentComponents.All.Contains(component))
        {
            errors.Add($"Field 'Component' is one of {string.Join(", ", AssessmentComponents.All)}.");
        }
        else if (AssessmentComponents.IsExam(component) && await IsSecondAsync(entry, component, ct))
        {
            errors.Add($"This class already has its {component} for this term. A term has one.");
        }

        if (context.EntryId is { } id && await IsBelowAScoreAsync(id, entry.RequiredDecimal("HighestPossibleScore"), ct))
        {
            errors.Add("A learner already has a higher score than this highest possible score.");
        }

        return errors;
    }

    private async Task<bool> IsSecondAsync(EntryReader entry, string component, CancellationToken ct)
    {
        var (taught, term, own) = (entry.RequiredReference("Class"), entry.RequiredReference("Term"), entry.EntryId);
        var held = await _session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.ClassRecordItem && c.Id != own && c.MatchesSql(
                "d.data -> 'Data' ->> 'Class' = ? AND d.data -> 'Data' ->> 'Term' = ? AND d.data -> 'Data' ->> 'Component' = ?",
                taught.ToString(), term.ToString(), component))
            .AnyAsync(ct);
        return held || (own == Guid.Empty && !_examsHere.Add((taught, term, component)));
    }

    private Task<bool> IsBelowAScoreAsync(Guid item, decimal highest, CancellationToken ct) =>
        _session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.Score && c.MatchesSql(
                "d.data -> 'Data' ->> 'Item' = ? AND (d.data -> 'Data' ->> 'Points')::numeric > ? AND coalesce(d.data -> 'Data' ->> 'Cleared', 'false') <> 'true'", item.ToString(), highest))
            .AnyAsync(ct);
}

internal sealed class ScoreHook(IDocumentSession session, TimeProvider clock) : GradeHook(session)
{
    private readonly MovedLearners _moved = new(session);

    public override string ContentType => SchoolTypes.Score;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        await _moved.HoldForAsync(await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct), [enrolment], ct);
        var taught = await HoldClassAsync(context, entry, ct);
        if (taught.RequiredReference("Teacher") != context.UserId)
        {
            return [NotYourClass];
        }

        var item = await FollowAsync(context, entry, "Item", SchoolTypes.ClassRecordItem, ct);
        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Item", "Enrolment"), .. await TermProblemsAsync(context, taught, item, ct),
            .. Clearing.Apply(context, entry, clock.Now(), "Points"),
        ];
        if (await _moved.SeatProblemAsync(taught, enrolment, item, ct) is { } seat)
        {
            errors.Add(seat);
        }

        if (item.RequiredReference("Class") != taught.EntryId)
        {
            errors.Add("The class record item belongs to another class.");
        }

        if (entry.RequiredDecimal("Points") > item.RequiredDecimal("HighestPossibleScore"))
        {
            errors.Add("The score is higher than the highest possible score.");
        }

        if (Clearing.IsCleared(entry))
        {
            return errors;
        }

        if (await _moved.BroughtProblemAsync(taught, enrolment, item.RequiredReference("Term"), ct) is { } brought)
        {
            errors.Add(brought);
        }

        if ((await OfLearnerAsync(SchoolTypes.ScoreExcuse, entry, ct)).Any(e => e.RequiredReference("Item") == item.EntryId))
        {
            errors.Add("This learner is excused from it. The excuse has to be cancelled before a score is recorded.");
        }

        if ((await OfLearnerAsync(SchoolTypes.OutsideGrade, entry, ct)).Any(e => e.RequiredReference("Term") == item.RequiredReference("Term")))
        {
            errors.Add("This learner has a grade from another school for this term, so no score is recorded in it.");
        }

        return errors;
    }
}

/// <summary>Whoever records an excuse is the one who approved it. A score and an excuse for one assessment cannot both stand.</summary>
internal sealed class ScoreExcuseHook(IDocumentSession session) : GradeHook(session)
{
    private readonly MovedLearners _moved = new(session);

    public override string ContentType => SchoolTypes.ScoreExcuse;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        await _moved.HoldForAsync(await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct), [enrolment], ct);
        var taught = await HoldClassAsync(context, entry, ct);
        var item = await FollowAsync(context, entry, "Item", SchoolTypes.ClassRecordItem, ct);
        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Item", "Class", "Enrolment"), .. await TermProblemsAsync(context, taught, item, ct),
        ];
        if (await _moved.SeatProblemAsync(taught, enrolment, item, ct) is { } seat)
        {
            errors.Add(seat);
        }

        if (item.RequiredReference("Class") != taught.EntryId)
        {
            errors.Add("The class record item belongs to another class.");
        }

        var stands = entry.YesNo("Cancelled") != true;
        if (stands && (await OfLearnerAsync(SchoolTypes.Score, entry, ct)).Any(s => s.RequiredReference("Item") == item.EntryId))
        {
            errors.Add("This learner already has a score for it.");
        }

        if (stands && await _moved.BroughtProblemAsync(taught, enrolment, item.RequiredReference("Term"), ct) is { } brought)
        {
            errors.Add(brought);
        }

        // Never the caller's to say.
        var before = context.Existing is { } held ? new EntryReader(entry.EntryId, ContentType, held) : null;
        context.Data["ApprovedBy"] = (stands ? context.UserId : before?.Reference("ApprovedBy") ?? context.UserId).ToString();
        return errors;
    }
}

internal sealed class OutsideGradeHook(IDocumentSession session) : GradeHook(session)
{
    private readonly MovedLearners _moved = new(session);

    public override string ContentType => SchoolTypes.OutsideGrade;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await HoldClassAsync(context, entry, ct);
        List<string> errors =
        [
            .. await SavedMeanwhileAsync(context, ct), .. Moved(context, entry, "Class", "Term", "Enrolment"), .. await TermProblemsAsync(context, taught, entry, ct),
            .. await SeatProblemsAsync(context, taught, entry, ct),
        ];
        var stands = entry.YesNo("Cancelled") != true;
        errors.AddRange(stands ? [.. await TaughtProblemsAsync(context, taught, entry, ct), .. await ValueProblemsAsync(context, taught, entry, ct)] : []);
        if (stands && await _moved.BroughtProblemAsync(
            taught, await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct), entry.RequiredReference("Term"), ct) is { } brought)
        {
            errors.Add(brought);
        }

        if (stands && await HasAScoreAsync(entry, ct))
        {
            errors.Add("This learner already has scores in this class and term, so a grade from another school cannot stand for it.");
        }

        if (stands && (await OfLearnerAsync(SchoolTypes.LearningRating, entry, ct)).Any(r => r.RequiredReference("Term") == entry.RequiredReference("Term")))
        {
            errors.Add("This learner already has a rating in this class and term, so one from another school cannot stand for it.");
        }

        return errors;
    }

    /// <summary>A number at a grade level that has ratings, or the other way round, would be on no card.</summary>
    private async Task<IReadOnlyList<string>> ValueProblemsAsync(IContentHookContext context, EntryReader taught, EntryReader entry, CancellationToken ct)
    {
        var policy = await PolicyAsync(context, taught, ct);
        if (!policy.IsGiven)
        {
            return policy.Reasons;
        }

        var (grade, code) = (entry.Int("Grade"), entry.Text("Code"));
        if (policy.Value.Descriptive is not { } ratings)
        {
            return grade is null || code is not null ? [$"{policy.Value.GradeLevel} is graded with numbers. Enter the grade in 'Grade' and leave 'Code' out."] : [];
        }

        return code is null || grade is not null
            ? [$"{policy.Value.GradeLevel} has ratings and no numbers. Enter the rating in 'Code', one of {string.Join(", ", ratings.Ratings.Value.Select(r => r.Code))}, and leave 'Grade' out."]
            : RatingCodes.Check(context, policy.Value, c => new DescriptiveRecord("The learning area", [c]), code);
    }

    private async Task<bool> HasAScoreAsync(EntryReader entry, CancellationToken ct)
    {
        var scores = (await Entries.OfClassAndLearnerAsync(SchoolTypes.Score, entry.RequiredReference("Class"), entry.RequiredReference("Enrolment"), ct))
            .Where(s => !Clearing.IsCleared(new EntryReader(s, SchoolTypes.Score)));
        return (await Entries.TargetsAsync(scores, "Item", ct)).Values
            .Any(i => new EntryReader(i, SchoolTypes.ClassRecordItem).Reference("Term") == entry.RequiredReference("Term"));
    }
}
