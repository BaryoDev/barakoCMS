using System.Globalization;
using barakoCMS.Core.Interfaces;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Features;
using PhSchool.Module.Mapping;

namespace PhSchool.Module.Hooks;

/// <summary>
/// Keeps what a paper on the checklist said before: the first day it came in is still known after somebody marked
/// it missing and received again.
/// </summary>
internal sealed class LearnerDocumentHook(TimeProvider clock) : SchoolHook
{
    /// <summary>Written by the server only: what it said until a day, oldest first.</summary>
    public const string Earlier = "Earlier";

    private const int Longest = 2000;

    public override string ContentType => SchoolTypes.LearnerDocument;

    protected override Task<IReadOnlyList<string>> CheckAsync(IContentHookContext context, EntryReader entry, CancellationToken ct)
    {
        context.Data.Remove(Earlier);
        if (context.Existing is null)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }

        var before = new EntryReader(entry.EntryId, ContentType, context.Existing);
        var history = before.Text(Earlier)?.Split("; ").ToList() ?? [];
        if (Changed(before, entry, "Status", "ReceivedOn").Any())
        {
            history.Add($"{Say(before.Text("Status"), before.Date("ReceivedOn"))} until {Written(clock.Today())}");
        }

        // The first one is the one that must stay.
        while (string.Join("; ", history).Length > Longest)
        {
            history.RemoveAt(1);
        }

        if (history.Count > 0)
        {
            context.Data[Earlier] = string.Join("; ", history);
        }

        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    private static string Say(string? status, DateOnly? on) => on is { } day ? $"{status} on {Written(day)}" : $"{status}";

    private static string Written(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
