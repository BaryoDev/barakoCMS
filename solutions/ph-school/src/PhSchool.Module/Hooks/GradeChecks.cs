using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Grading;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;
using PhSchool.Rules.Grading;

namespace PhSchool.Module.Hooks;

/// <summary>What every record behind a grade is held to: one write at a time for a class, and none in a locked term.</summary>
internal abstract class GradeHook(IDocumentSession session) : SchoolHook
{
    public const string TermIsLocked = "This term is locked for this class. It has to be reopened first, with a reason.";

    public const string ChangedMeanwhile = "Somebody else saved this at the same moment. Read it again and then change it.";

    public const string NotYourClass = "Only the teacher of this class may write in its record.";

    /// <summary>Read on the session of the write, after the lock it holds.</summary>
    protected SchoolEntries Entries { get; } = new(session);

    /// <summary>Holds the class, so what is read after this is what the write is added to.</summary>
    protected async Task<EntryReader> HoldClassAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        await TermStates.HoldClassAsync(session, entry.RequiredReference("Class"), ct);
        return await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct);
    }

    /// <summary>Why nothing about this class and term can be written now.</summary>
    /// <param name="termOf">The entry that names the term: the record itself, or the assessment a score is for.</param>
    protected async Task<IReadOnlyList<string>> TermProblemsAsync(IContentHookContext context, EntryReader taught, EntryReader termOf, CancellationToken ct)
    {
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var term = await FollowAsync(context, termOf, "Term", SchoolTypes.Term, ct);
        if (term.RequiredReference("SchoolYear") != section.RequiredReference("SchoolYear"))
        {
            return ["The term belongs to another school year than the class."];
        }

        return (await TermStates.OfAsync(Entries, taught.EntryId, term.EntryId, ct)).Locked ? [TermIsLocked] : [];
    }

    /// <summary>Why nothing new is recorded in a term the learning area is not taught in, or an empty list. The report card has no place for it.</summary>
    protected static async Task<IReadOnlyList<string>> TaughtProblemsAsync(IContentHookContext context, EntryReader taught, EntryReader termOf, CancellationToken ct)
    {
        var number = (await FollowAsync(context, termOf, "Term", SchoolTypes.Term, ct)).RequiredInt("Number");
        return SheetClasses.TermsTaughtOf(taught) is { } terms && !terms.Contains(number) ? [$"This class is not taught in term {number}."] : [];
    }

    /// <summary>The rules for the grade level of a class, as the school adopted them for its year.</summary>
    protected async Task<Answer<GradingPolicy>> PolicyAsync(IContentHookContext context, EntryReader taught, CancellationToken ct)
    {
        var section = await FollowAsync(context, taught, "Section", SchoolTypes.Section, ct);
        var year = await FollowAsync(context, section, "SchoolYear", SchoolTypes.SchoolYear, ct);
        return (await new GradeSheets(session).PolicyAsync(year.EntryId, new(year.RequiredInt("StartYear")), section.RequiredGradeLevel("GradeLevel"), ct)).Policy;
    }

    protected static async Task<IReadOnlyList<string>> SeatProblemsAsync(IContentHookContext context, EntryReader taught, EntryReader entry, CancellationToken ct) =>
        (await FollowAsync(context, entry, "Enrolment", SchoolTypes.Enrolment, ct)).Reference("Section") != taught.RequiredReference("Section")
            ? ["The learner is not in the section of this class."]
            : [];

    /// <summary>
    /// An update is checked against the entry as the caller's request read it. One that somebody saved while
    /// this request waited for the class would be written over without a word.
    /// </summary>
    protected async Task<IReadOnlyList<string>> SavedMeanwhileAsync(IContentHookContext context, CancellationToken ct)
    {
        if (context.EntryId is not { } id || context.Existing is not { } read)
        {
            return [];
        }

        // On a session of its own: loading on the writer's would replace the version its save is bound to.
        await using var committed = session.DocumentStore.QuerySession(session.TenantId);
        var now = await committed.LoadAsync<Content>(id, ct);
        var before = new EntryReader(id, ContentType, read);
        return now is null || now.Data.Keys.Union(read.Keys).Any(f => !before.SameAs(new EntryReader(now, ContentType), f)) ? [ChangedMeanwhile] : [];
    }

    /// <summary>The entries of a type this class has about this learner, without what was cancelled or cleared.</summary>
    protected async Task<IReadOnlyList<EntryReader>> OfLearnerAsync(string type, EntryReader entry, CancellationToken ct) =>
    [
        .. (await Entries.OfClassAndLearnerAsync(type, entry.RequiredReference("Class"), entry.RequiredReference("Enrolment"), ct))
            .Select(e => new EntryReader(e, type))
            .Where(e => e.YesNo("Cancelled") != true && !Clearing.IsCleared(e)),
    ];
}
