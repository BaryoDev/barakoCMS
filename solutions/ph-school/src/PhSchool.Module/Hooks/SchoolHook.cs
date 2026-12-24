using barakoCMS.Core.Interfaces;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>A hook for one school type. A field it cannot read refuses the write.</summary>
internal abstract class SchoolHook : IContentLifecycleHook
{
    public abstract string ContentType { get; }

    public async Task<IReadOnlyList<string>> BeforeSaveAsync(IContentHookContext context, CancellationToken ct)
    {
        try
        {
            return await CheckAsync(context, new EntryReader(context.EntryId ?? Guid.Empty, ContentType, context.Data), ct);
        }
        catch (EntryValueException e)
        {
            return [e.EntryId == (context.EntryId ?? Guid.Empty) ? e.FieldMessage : e.Message];
        }
    }

    protected abstract Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct);

    /// <summary>The entry a reference field points at, in the school of this write.</summary>
    protected static async Task<EntryReader> FollowAsync(
        IContentHookContext context, EntryReader from, string field, string type, CancellationToken ct)
    {
        var target = await context.Reader.GetAsync(from.RequiredReference(field), ct);
        return target is null ? throw from.Unreadable(field, "points at no entry of this school") : new EntryReader(target, type);
    }

    /// <summary>One learner's enrolments and ledger change one write at a time.</summary>
    protected static Task LockLearnerAsync(IContentHookContext context, Guid learner, CancellationToken ct) =>
        context.LockAsync($"phschool:learner:{learner}", ct);

    /// <summary>What an update may not change. A record moved to another learner would carry the old one's history with it.</summary>
    protected static IEnumerable<string> Moved(IContentHookContext context, EntryReader entry, params string[] fields) =>
        context.Existing is null
            ? []
            : Changed(new EntryReader(entry.EntryId, entry.ContentType, context.Existing), entry, fields).Select(CannotChange);

    protected static IEnumerable<string> Changed(EntryReader before, EntryReader after, params string[] fields) =>
        fields.Where(f => !before.SameAs(after, f));

    protected static string CannotChange(string field) => $"Field '{field}' cannot be changed. Make a new entry instead.";
}
