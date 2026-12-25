using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Hooks;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Guards;

/// <summary>The part of the last check that is about grades. A locked term stays as it is, and so does the record of who locked it.</summary>
internal static class GradeRecords
{
    /// <summary>What was done once and never changes, with the field its hook gives it.</summary>
    private static readonly IReadOnlyDictionary<string, string> Kept = new Dictionary<string, string>
    {
        [SchoolTypes.TermLock] = "Step", [SchoolTypes.TermReopening] = "Step", [SchoolTypes.ReportCardIssue] = "Version",
    };

    private static readonly string[] BehindAGrade =
    [
        SchoolTypes.ClassRecordItem, SchoolTypes.Score, SchoolTypes.ScoreExcuse, SchoolTypes.LearningRating, SchoolTypes.YearEndRating, SchoolTypes.OutsideGrade,
        SchoolTypes.MovedTermDecision,
    ];

    public static bool IsKept(Content entry) => Kept.ContainsKey(entry.ContentType);

    /// <summary>Why a kept record cannot be saved this way, or null.</summary>
    public static string? SaveProblem(Content entry, bool isNewOrSame) =>
        !isNewOrSame ? TermStepHook.Stays
        : !entry.Data.ContainsKey(Kept[entry.ContentType]) ? "This record has to be made through the entries route or its own, which check it."
        : null;

    /// <summary>Keeps a lock of the term out while something behind its grades is erased.</summary>
    public static async Task HoldAsync(IDocumentSession session, IEnumerable<Content> going, CancellationToken ct)
    {
        foreach (var taught in going.Where(e => BehindAGrade.Contains(e.ContentType)).Select(e => new EntryReader(e, e.ContentType).Reference("Class")).OfType<Guid>().Distinct().Order())
        {
            await TermStates.HoldClassAsync(session, taught, ct);
        }
    }

    /// <summary>Why these entries cannot be removed, or null.</summary>
    /// <param name="committed">A session that reads what is stored now.</param>
    /// <param name="going">The entries as they are stored.</param>
    /// <param name="ct">Stops the reads.</param>
    public static async Task<string?> RemovalProblemAsync(IQuerySession committed, IReadOnlyCollection<Content> going, CancellationToken ct)
    {
        if (going.Any(IsKept))
        {
            return TermStepHook.Stays;
        }

        var entries = new SchoolEntries(committed);
        Guid[] classes =
        [
            .. going.Where(e => e.ContentType == SchoolTypes.Class).Select(e => e.Id),
            .. going.Where(e => BehindAGrade.Contains(e.ContentType)).Select(e => new EntryReader(e, e.ContentType).Reference("Class")).OfType<Guid>(),
        ];
        if (await TermStates.AnyLockedAsync(entries, [.. classes.Distinct()], ct))
        {
            return GradeHook.TermIsLocked;
        }

        foreach (var entry in going.Where(e => BehindAGrade.Contains(e.ContentType)))
        {
            if (await new UsedGrades(committed).ProblemAsync(new EntryReader(entry, entry.ContentType), ct) is { } used)
            {
                return used;
            }
        }

        return null;
    }
}
