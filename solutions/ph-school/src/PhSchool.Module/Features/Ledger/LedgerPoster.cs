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

/// <summary>Writes to a learner's account and tells what was flagged.</summary>
internal sealed class LedgerPoster(SchoolWriter writer, LedgerPosting posting)
{
    public Task<PostResult> PostAsync(HttpContext http, Dictionary<string, object> data, CancellationToken ct) =>
        CreateAsync(http, SchoolTypes.LedgerEntry, data, ct);

    public Task<PostResult> PlanAsync(HttpContext http, Dictionary<string, object> instalment, CancellationToken ct) =>
        CreateAsync(http, SchoolTypes.Instalment, instalment, ct);

    private async Task<PostResult> CreateAsync(HttpContext http, string type, Dictionary<string, object> data, CancellationToken ct)
    {
        var result = await writer.CreateAsync(http, type, data, ct);
        return new PostResult(
            result.Status, result.Errors,
            result.Entry is { } entry ? new PostedLedgerEntry(entry.Id, entry.Data.GetValueOrDefault("Number") as string, Flag.From(posting.Flags)) : null)
        {
            UsedBy = posting.UsedBy,
        };
    }
}
