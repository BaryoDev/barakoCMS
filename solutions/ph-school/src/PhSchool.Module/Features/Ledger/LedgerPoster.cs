using barakoCMS.Models;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;

namespace PhSchool.Module.Features.Ledger;

/// <summary>What an endpoint posted, or why it was refused.</summary>
internal sealed record PostResult(int Status, IReadOnlyList<string> Errors, PostedLedgerEntry? Entry)
{
    /// <summary>The payments that already have the receipt number, when that is why it was refused.</summary>
    public IReadOnlyList<Content> UsedBy { get; init; } = [];
}

internal sealed record PostedLedgerEntry(Guid Id, string? Number, IReadOnlyList<Flag> Flags);

/// <summary>Posts one entry to a learner's account and tells what was flagged.</summary>
internal sealed class LedgerPoster(SchoolWriter writer, LedgerPosting posting)
{
    public async Task<PostResult> PostAsync(HttpContext http, Dictionary<string, object> data, CancellationToken ct)
    {
        var result = await writer.CreateAsync(http, SchoolTypes.LedgerEntry, data, ct);
        return new PostResult(
            result.Status, result.Errors,
            result.Entry is { } entry ? new PostedLedgerEntry(entry.Id, entry.Data.GetValueOrDefault("Number") as string, Flag.From(posting.Flags)) : null)
        {
            UsedBy = posting.UsedBy,
        };
    }
}
