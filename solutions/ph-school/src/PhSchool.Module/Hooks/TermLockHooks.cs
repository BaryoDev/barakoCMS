using barakoCMS.Core.Interfaces;
using barakoCMS.Models;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Grading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Locks and reopenings take turns, each one the next step of its class and term. The step, who and when are
/// the server's to say. Neither ever changes.
/// </summary>
internal abstract class TermStepHook(IDocumentSession session, TimeProvider clock, bool locks) : GradeHook(session)
{
    public const string Stays = "It is a record of what was done, so it cannot be changed or removed.";

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (!context.IsCreate)
        {
            return [Stays];
        }

        var named = await FollowAsync(context, entry, "Class", SchoolTypes.Class, ct);
        var section = await FollowAsync(context, named, "Section", SchoolTypes.Section, ct);
        await TermStates.HoldYearAsync(session, section.RequiredReference("SchoolYear"), ct);
        await TermStates.HoldSectionAsync(session, section.EntryId, ct);
        var taught = await HoldClassAsync(context, entry, ct);
        var term = await FollowAsync(context, entry, "Term", SchoolTypes.Term, ct);
        if (term.RequiredReference("SchoolYear") != section.RequiredReference("SchoolYear"))
        {
            return ["The term belongs to another school year than the class."];
        }

        var state = await TermStates.OfAsync(Entries, taught.EntryId, term.EntryId, ct);
        if (state.Locked == locks)
        {
            return [locks ? "This term is already locked for this class." : "This term is not locked for this class."];
        }

        if (await RefuseAsync(context, taught, ct) is { } why)
        {
            return [why];
        }

        var now = clock.Now();
        context.Data["Step"] = state.Steps + 1;
        context.Data["By"] = context.UserId.ToString();
        context.Data["At"] = now;
        await KeepAsync(context, taught, term, state.Steps + 1, now, ct);
        return [];
    }

    protected virtual Task KeepAsync(IContentHookContext context, EntryReader taught, EntryReader term, int step, string now, CancellationToken ct) => Task.CompletedTask;

    protected virtual Task<string?> RefuseAsync(IContentHookContext context, EntryReader taught, CancellationToken ct) => Task.FromResult<string?>(null);
}

/// <summary>The teacher of the class locks it, and so does whoever may lock any class.</summary>
internal sealed class TermLockHook(IDocumentSession session, TimeProvider clock, SchoolCaller caller) : TermStepHook(session, clock, locks: true)
{
    private readonly IDocumentSession _session = session;

    public override string ContentType => SchoolTypes.TermLock;

    protected override async Task<string?> RefuseAsync(IContentHookContext context, EntryReader taught, CancellationToken ct) =>
        taught.RequiredReference("Teacher") == context.UserId || await caller.HoldsAsync(context.UserId, SchoolCapabilities.LockAnyTerm, ct)
            ? null
            : "Only the teacher of this class, or somebody who may lock any class, locks a term.";

    /// <summary>The grades are kept as they are now, so that nothing written later changes them.</summary>
    protected override async Task KeepAsync(IContentHookContext context, EntryReader taught, EntryReader term, int step, string now, CancellationToken ct)
    {
        var section = await _session.LoadAsync<Content>(taught.RequiredReference("Section"), ct);
        var sheet = await new GradeSheets(_session).OfSectionAsync(section!, null, ct);
        context.Store(LockedTerm.Of(sheet, taught.EntryId, sheet.Terms.Single(t => t.Id == term.EntryId), step, now));
    }
}

internal sealed class TermReopeningHook(IDocumentSession session, TimeProvider clock) : TermStepHook(session, clock, locks: false)
{
    public override string ContentType => SchoolTypes.TermReopening;
}
