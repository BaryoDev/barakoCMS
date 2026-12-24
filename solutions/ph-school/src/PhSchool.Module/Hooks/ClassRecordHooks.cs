using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using Marten.Linq.MatchesSql;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>What both halves of a class record are held to. Only the teacher of the class writes in it, whatever else a caller may do.</summary>
internal abstract class ClassRecordHook : SchoolHook
{
    protected const string NotYourClass = "Only the teacher of this class may write in its record.";

    // Taken by both hooks, so the highest possible score cannot drop while a score is being saved.
    protected static Task LockItemAsync(IContentHookContext context, Guid item, CancellationToken ct) =>
        context.LockAsync($"phschool:item:{item}", ct);
}

internal sealed class ClassRecordItemHook(IDocumentSession session) : ClassRecordHook
{
    public override string ContentType => SchoolTypes.ClassRecordItem;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct);
        if (taught.RequiredReference("Teacher") != context.UserId)
        {
            return [NotYourClass];
        }

        var errors = Moved(context, entry, "Class", "Term").ToList();
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var term = await FollowAsync(context, entry, "Term", SchoolTypes.Term, ct);
        if (term.RequiredReference("SchoolYear") != section.RequiredReference("SchoolYear"))
        {
            errors.Add("The term belongs to another school year than the class.");
        }

        if (context.EntryId is { } id && await IsBelowAScoreAsync(context, id, entry.RequiredDecimal("HighestPossibleScore"), ct))
        {
            errors.Add("A learner already has a higher score than this highest possible score.");
        }

        return errors;
    }

    private async Task<bool> IsBelowAScoreAsync(IContentHookContext context, Guid item, decimal highest, CancellationToken ct)
    {
        await LockItemAsync(context, item, ct);
        return await session.Query<Content>()
            .Where(c => c.ContentType == SchoolTypes.Score && c.MatchesSql(
                "d.data -> 'Data' ->> 'Item' = ? AND (d.data -> 'Data' ->> 'Points')::numeric > ?", item.ToString(), highest))
            .AnyAsync(ct);
    }
}

internal sealed class ScoreHook : ClassRecordHook
{
    public override string ContentType => SchoolTypes.Score;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var taught = await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct);
        if (taught.RequiredReference("Teacher") != context.UserId)
        {
            return [NotYourClass];
        }

        await LockItemAsync(context, entry.RequiredReference("Item"), ct);
        var errors = Moved(context, entry, "Item", "Enrolment").ToList();
        var item = await FollowAsync(context, entry, "Item", SchoolTypes.ClassRecordItem, ct);
        if (item.RequiredReference("Class") != taught.EntryId)
        {
            errors.Add("The class record item belongs to another class.");
        }

        if (entry.RequiredDecimal("Points") > item.RequiredDecimal("HighestPossibleScore"))
        {
            errors.Add("The score is higher than the highest possible score.");
        }

        var enrolment = await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct);
        if (enrolment.Reference("Section") != taught.RequiredReference("Section"))
        {
            errors.Add("The learner is not in the section of this class.");
        }

        return errors;
    }
}
