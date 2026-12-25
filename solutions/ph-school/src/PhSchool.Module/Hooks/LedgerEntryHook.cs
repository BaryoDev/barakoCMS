using barakoCMS.Core.Interfaces;
using Marten;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Loading;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Posts a ledger entry once, under a lock per learner, and refuses every change after that. Two
/// people voiding the same entry at one moment take turns, and the second finds it voided.
/// </summary>
internal sealed class LedgerEntryHook(IDocumentSession session, LedgerPosting posting) : SchoolHook
{
    internal const string Posted = "A posted ledger entry cannot be changed or removed. Void it and post the right one.";

    public override string ContentType => SchoolTypes.LedgerEntry;

    protected override async Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        if (!context.IsCreate)
        {
            return [Posted];
        }

        var account = await context.Reader.GetAsync(entry.RequiredReference("Enrolment"), ct)
            ?? throw entry.Unreadable("Enrolment", "points at no entry of this school");
        var enrolment = new EntryReader(account, SchoolTypes.Enrolment);
        await SchoolLock.HoldAsync(session, SchoolLock.LearnerKey(enrolment.RequiredReference("Learner")), ct);
        var year = await context.Reader.GetAsync(enrolment.RequiredReference("SchoolYear"), ct)
            ?? throw enrolment.Unreadable("SchoolYear", "points at no entry of this school");
        return await posting.PlaceAsync(context, entry, SchoolMapper.ToEnrolment(account, year), SchoolMapper.ToPostingWindow(new EntryReader(year, SchoolTypes.SchoolYear)), ct);
    }
}
