using barakoCMS.Core.Interfaces;
using barakoCMS.Features.Queries.Run;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Screens.Tile;

/// <summary>
/// GET /api/screens/{slug}/tiles/{tile}/data. The figures of one tile of a dashboard, computed for the caller.
/// </summary>
/// <remarks>
/// Any signed-in caller whose own roles are listed on the dashboard. A dashboard the caller is not listed on, and a
/// tile it does not have, answer 404 with the body of a slug that is not there. The saved query is run as the caller, so
/// two callers get the figures their own field and row rules give, never the dashboard's roles'. Every refusal that comes
/// from the saved query or from the caller's rules answers one fixed sentence, so the answer teaches nothing about the
/// query. The size of the work, a bad date, and the rate limit are told in their own words. Nothing is cached or stored.
/// </remarks>
internal sealed class Endpoint(
    IQuerySession session,
    ScreenReader reader,
    IPermissionResolver permissions,
    ISensitivityService sensitivity,
    ScreenTileSources sources,
    ModuleTileRun moduleRun) : EndpointWithoutRequest<Response>
{
    public override void Configure()
    {
        Get("/api/screens/{slug}/tiles/{tile}/data");
        Options(x => x.RequireRateLimiting(RateLimitSetup.ScreenTileDataPolicy));
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";

        var slug = Route<string>("slug") ?? string.Empty;
        var name = Route<string>("tile") ?? string.Empty;
        var screen = await session.Query<ScreenDefinition>().FirstOrDefaultAsync(s => s.Slug == slug, ct);

        // Read before the tile is looked for, so a slug that is not there, a hidden dashboard and a tile that is not there
        // each do the same reads and the time does not tell them apart.
        var held = await reader.CallerRoleIdsAsync(User, ct);
        var tile = screen?.Kind == ScreenKinds.Dashboard
            ? screen.Tiles?.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.Ordinal))
            : null;

        // A tile whose module is gone is a tile the dashboard no longer has, and it is looked for in memory, so it costs what a missing tile costs.
        if (tile?.Source is { } source && !sources.IsInstalled(source))
        {
            tile = null;
        }

        if (screen is null || tile is null || !ScreenReader.IsFor(screen, held))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        var dates = TileDates.Read(screen, tile, HttpContext.Request.Query);
        if (dates.Problem is not null)
        {
            AddError(dates.Problem);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        if (tile.Source is not null)
        {
            await SendOutcomeAsync(await moduleRun.RunAsync(tile, dates, User, TileHold.From(HttpContext), ct), ct);
            return;
        }

        var query = dates.Broken
            ? null
            : await session.Query<QueryDefinition>().FirstOrDefaultAsync(q => q.Slug == tile.Query && q.DeletedAt == null, ct);
        if (query is null || ScreenTileFit.Problem(tile, query) is not null || !await MayReadTypeAsync(query, ct))
        {
            await UnavailableAsync(ct);
            return;
        }

        var result = await new AggregateQuery(session, permissions, sensitivity) { RequireReadRules = true }.RunAsync(query, User, dates.From, dates.To, execute: true, ct);
        if (!result.Ok)
        {
            await RefuseAsync(result, tile, dates, ct);
            return;
        }

        if (TileAnswer.Of(tile, result) is not { } answer)
        {
            AddError(TileMessages.TooManyGroups);
            await Send.ErrorsAsync(400, ct);
            return;
        }

        await Send.OkAsync(answer, ct);
    }

    /// <summary>
    /// Whether the caller has a Read rule on the query's type. A caller with none reads nothing there, and the aggregate
    /// may still plan cleanly and answer zeros, which would say the type exists and holds no rows for them.
    /// </summary>
    private async Task<bool> MayReadTypeAsync(QueryDefinition query, CancellationToken ct) =>
        await ActingCaller.LoadAsync(session, User, ct) is { } user
        && await permissions.CanPerformActionAsync(user, query.ContentType, "read", null, ct);

    private async Task RefuseAsync(AggregateResult result, ScreenTile tile, TileDates dates, CancellationToken ct)
    {
        if (result.SentDays)
        {
            // A day the caller sent clashes with the other end of the saved range. The parameter is named, the day and the saved end are not.
            AddError(dates.From is not null ? $"The parameter '{tile.From}' is later than the end of the range." : $"The parameter '{tile.To}' is earlier than the start of the range.");
            await Send.ErrorsAsync(400, ct);
            return;
        }

        if (!result.Capacity)
        {
            await UnavailableAsync(ct);
            return;
        }

        AddError(TileMessages.Capacity(result.Refusal!));
        await Send.ErrorsAsync(400, ct);
    }

    private async Task SendOutcomeAsync(TileOutcome outcome, CancellationToken ct)
    {
        if (outcome.Answer is not null)
        {
            await Send.OkAsync(outcome.Answer, ct);
            return;
        }

        AddError(outcome.Message!);
        await Send.ErrorsAsync(outcome.Status, ct);
    }

    private async Task UnavailableAsync(CancellationToken ct)
    {
        AddError(TileMessages.Unavailable);
        await Send.ErrorsAsync(403, ct);
    }
}
