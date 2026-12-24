using System.Security.Claims;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using barakoCMS.Modules;
using Marten;
using Microsoft.AspNetCore.Http;
using PhSchool.Module.ContentTypes;
using PhSchool.Module.Hooks;

namespace PhSchool.Module.Features.Ledger;

/// <summary>What an endpoint posted, or why it was refused.</summary>
internal sealed record PostResult(int Status, IReadOnlyList<string> Errors, PostedLedgerEntry? Entry);

internal sealed record PostedLedgerEntry(Guid Id, string? Number, IReadOnlyList<Flag> Flags);

/// <summary>Writes to a learner's account through core's create path, so an endpoint is held to the hooks and roles like any other caller.</summary>
internal sealed class LedgerPoster(IDocumentSession session, IContentCreator creator, SchoolCaller caller, LedgerPosting posting)
{
    public Task<PostResult> PostAsync(HttpContext http, Dictionary<string, object> data, CancellationToken ct) =>
        CreateAsync(http, SchoolTypes.LedgerEntry, data, ct);

    public Task<PostResult> PlanAsync(HttpContext http, Dictionary<string, object> instalment, CancellationToken ct) =>
        CreateAsync(http, SchoolTypes.Instalment, instalment, ct);

    private async Task<PostResult> CreateAsync(HttpContext http, string type, Dictionary<string, object> data, CancellationToken ct)
    {
        var request = new ContentCreateRequest { ContentType = type, Data = data, Permitted = (r, token) => MayPostAsync(http.User, r, token) };
        http.User.TryGetUserId(out var userId);
        var errors = await creator.CheckAsync(request, userId, http, null, ct);
        if (errors.Count > 0)
        {
            return new PostResult(request.Forbidden ? 403 : 400, errors, null);
        }

        var entry = await creator.StageAsync(request, userId, null, ct);
        await session.SaveChangesAsync(ct);
        return new PostResult(200, [], new PostedLedgerEntry(entry.Id, request.Data.GetValueOrDefault("Number") as string, Flag.From(posting.Flags)));
    }

    private Task<bool> MayPostAsync(ClaimsPrincipal user, ContentCreateRequest request, CancellationToken ct) =>
        caller.MayAsync(user, "create", new Content { ContentType = request.ContentType, Data = request.Data }, ct);
}
