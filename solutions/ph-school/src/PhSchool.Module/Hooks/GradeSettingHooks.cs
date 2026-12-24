using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;
using PhSchool.Rules.Model;

namespace PhSchool.Module.Hooks;

/// <summary>Settings a grade is worked out with. They cannot change under a locked term, because its grades would change with them.</summary>
internal static class LockedGrades
{
    public const string Fixed = "A locked term was graded with it. Reopen every locked term it touches first.";

    /// <summary>Whether a term of any class of the school year is locked. No term locks or reopens while the caller holds this.</summary>
    public static async Task<bool> InYearAsync(IDocumentSession session, SchoolEntries entries, Guid year, CancellationToken ct)
    {
        await TermStates.HoldYearAsync(session, year, ct);
        return await AnyInYearAsync(entries, year, ct);
    }

    /// <summary>The same without holding anything, so it can be out of date a moment later.</summary>
    public static async Task<bool> AnyInYearAsync(SchoolEntries entries, Guid year, CancellationToken ct)
    {
        var sections = await entries.PointingAtAsync(SchoolTypes.Section, "SchoolYear", year, SchoolEntries.MostInASchool, ct);
        var classes = await entries.PointingAtAnyAsync(SchoolTypes.Class, "Section", [.. sections.Select(s => s.Id)], SchoolEntries.MostInASchool, ct);
        return await TermStates.AnyLockedAsync(entries, [.. classes.Select(c => c.Id)], ct);
    }
}

internal sealed class ClassHook(IDocumentSession session) : SchoolHook
{
    public const string Accept = "AcceptOpenAverages";

    public const string OpensAverages =
        "Every term of this section is locked. A new class has no grades yet, so nobody in the section would have a general average or be promoted until it is graded and locked. "
        + $"To add it all the same, send {Accept} as true.";

    private readonly SchoolEntries _entries = new(session);

    public override string ContentType => SchoolTypes.Class;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Section", "Subject").ToList();
        if (entry.Reference("PartOf") == entry.RequiredReference("Subject"))
        {
            errors.Add("Field 'PartOf' names the learning area this subject is a part of, which is another one.");
        }

        if (context.Existing is { } held && Changed(new EntryReader(entry.EntryId, ContentType, held), entry, "WeightGroup", "Units", "PartOf", "TermsTaught").Any())
        {
            await TermStates.HoldClassAsync(session, entry.EntryId, ct);
            errors.AddRange(await TermStates.AnyLockedAsync(_entries, [entry.EntryId], ct) ? [LockedGrades.Fixed] : []);
        }

        if (context.IsCreate && entry.YesNo(Accept) != true)
        {
            // The same lock as a lock of a term, so the last one cannot come in beside this.
            var section = await FollowAsync(context, entry, "Section", SchoolTypes.Section, ct);
            await TermStates.HoldSectionAsync(session, section.EntryId, ct);
            errors.AddRange(await TermStates.IsYearClosedAsync(_entries, section, ct) ? [OpensAverages] : []);
        }

        return errors;
    }
}

/// <summary>The name of a subject says which weights it uses.</summary>
internal sealed class SubjectHook(IDocumentSession session) : SchoolHook
{
    private readonly SchoolEntries _entries = new(session);

    public override string ContentType => SchoolTypes.Subject;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (!Moved(context, entry, "Name").Any())
        {
            return [];
        }

        var taught = new List<Guid>();
        foreach (var field in new[] { "Subject", "PartOf" })
        {
            taught.AddRange((await _entries.PointingAtAsync(SchoolTypes.Class, field, entry.EntryId, SchoolEntries.MostInASchool, ct)).Select(c => c.Id));
        }

        foreach (var one in taught.Distinct().Order())
        {
            await TermStates.HoldClassAsync(session, one, ct);
        }

        return await TermStates.AnyLockedAsync(_entries, [.. taught.Distinct()], ct) ? [LockedGrades.Fixed] : [];
    }
}

/// <summary>A term keeps its place once something was recorded in it.</summary>
internal sealed class SchoolTermHook(IDocumentSession session) : SchoolHook
{
    private readonly SchoolEntries _entries = new(session);

    private static readonly string[] Records = [SchoolTypes.ClassRecordItem, SchoolTypes.LearningRating, SchoolTypes.OutsideGrade, SchoolTypes.TermLock];

    public override string ContentType => SchoolTypes.Term;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = entry.RequiredDate("EndsOn") < entry.RequiredDate("StartsOn") ? ["Field 'EndsOn' is before the first day of the term."] : new List<string>();
        if (Moved(context, entry, "SchoolYear", "Number").Any() && await IsUsedAsync(entry.EntryId, ct))
        {
            errors.Add("Grades were recorded in this term, so its school year and number cannot change.");
        }

        return errors;
    }

    private async Task<bool> IsUsedAsync(Guid term, CancellationToken ct)
    {
        foreach (var type in Records)
        {
            if (await _entries.AnyPointsAtAsync(type, "Term", term, ct))
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed class GradingPolicyHook(IDocumentSession session) : SchoolHook
{
    private readonly SchoolEntries _entries = new(session);

    public override string ContentType => SchoolTypes.GradingPolicy;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "SchoolYear").ToList();
        var year = await FollowAsync(context, entry, "SchoolYear", SchoolTypes.SchoolYear, ct);
        var weights = context.EntryId is { } id ? await _entries.PointingAtAsync(SchoolTypes.ApprovedWeights, "Policy", id, SchoolEntries.MostPerLearner, ct) : [];
        errors.AddRange(Problems(entry, [.. weights.Select(w => new EntryReader(w, SchoolTypes.ApprovedWeights))]));
        // Writing down after a lock what every grade was worked out with already changes none of them.
        var changesNothing = context.IsCreate && AdoptedPolicy.Read(entry, []) == new AdoptedPolicy(new PolicyAdoption(AdoptionKind.AsWritten), new SchoolChoices(), null);
        errors.AddRange(!changesNothing && await LockedGrades.InYearAsync(session, _entries, year.EntryId, ct) ? [LockedGrades.Fixed] : []);
        return errors;
    }

    /// <summary>What the rules find wrong with an adoption record. That the order was not adopted is an answer and no problem.</summary>
    internal static IReadOnlyList<string> Problems(EntryReader policy, IReadOnlyList<EntryReader> weights)
    {
        var adopted = AdoptedPolicy.Read(policy, weights);
        var answer = GradingPolicyTable.For(
            new SchoolYear(GradingPolicyTable.LastYear), new GradeLevel(12), adopted.Adoption, adopted.Choices, adopted.Changes);
        return answer.IsGiven || adopted.Adoption.Kind == AdoptionKind.NotAdopted ? [] : answer.Reasons;
    }
}

internal sealed class ApprovedWeightsHook(IDocumentSession session) : SchoolHook
{
    private readonly SchoolEntries _entries = new(session);

    public override string ContentType => SchoolTypes.ApprovedWeights;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        var errors = Moved(context, entry, "Policy", "WeightGroup").ToList();
        var policy = await FollowAsync(context, entry, "Policy", SchoolTypes.GradingPolicy, ct);
        errors.AddRange(GradingPolicyHook.Problems(policy, [entry]));
        errors.AddRange(await LockedGrades.InYearAsync(session, _entries, policy.RequiredReference("SchoolYear"), ct) ? [LockedGrades.Fixed] : []);
        return errors;
    }
}
