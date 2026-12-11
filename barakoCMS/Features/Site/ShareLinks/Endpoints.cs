using System.Security.Cryptography;
using System.Text;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Infrastructure.Security;
using barakoCMS.Infrastructure.Services;
using barakoCMS.Models;
using FastEndpoints;
using FluentValidation;
using Marten;
using Marten.Patching;
using Microsoft.AspNetCore.WebUtilities;

namespace barakoCMS.Features.Site.ShareLinks;

/// <summary>What a link opens. Read off the stored link, so it cannot say one thing and open another.</summary>
internal static class ShareLinkScope
{
    public const string Site = "site";
    public const string Entry = "entry";
    public const string Page = "page";

    public static string Of(SiteShareLink link) =>
        link.EntryId is null ? Site : link.Path is null ? Entry : Page;
}

internal static class ShareLinkKeys
{
    public const string SiteType = "site";

    public const int MaxLabelLength = 100;

    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(30);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(90);

    /// <summary>
    /// <see cref="MaxLifetime"/> in whole days, rounded down, which is what the list reports. Rounded
    /// down so the reported number is never past what the create validator allows.
    /// </summary>
    public static int MaxExpiryDays => (int)Math.Floor(MaxLifetime.TotalDays);

    /// <summary>
    /// Active links per tenant, so the list an editor manages stays short. Redemption checks the key
    /// itself (its signature, or its stored hash for a key made before keys were signed), so it does
    /// not depend on this: two concurrent creates can pass it, and every link still redeems.
    /// </summary>
    public const int MaxActive = 100;

    /// <summary>
    /// Active links per entry, for the same reason. Links issued by <c>POST /api/preview</c> are
    /// counted apart, under <see cref="MaxPreviewPerEntry"/>.
    /// </summary>
    public const int MaxActivePerEntry = 20;

    /// <summary>
    /// Live preview tokens per entry. <c>POST /api/preview</c> has no answer for a full list, so
    /// past this it drops the entry's oldest tokens to make room instead of refusing.
    /// </summary>
    public const int MaxPreviewPerEntry = 20;

    /// <summary>Longer than any key this API issues, so an oversized body is not hashed.</summary>
    private const int MaxKeyLength = 256;

    public static string NewKey() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// The signed link purpose of site, entry and page links. A preview token has its own, so the
    /// signing key differs and neither validates as the other.
    /// </summary>
    public const string Purpose = "site-share";

    /// <summary>
    /// Makes the key for <paramref name="link"/> as a signed link under <see cref="Purpose"/>, naming
    /// the row and lasting until its <c>ExpiresAt</c>, and sets the row's hash and signed link id.
    /// Returns the key.
    /// </summary>
    /// <remarks>
    /// The row stays under the hash of the whole key, the plain one for a link to the site and the
    /// entry one for the rest, as a random key was. A build from before signed keys, running beside
    /// this one during a rolling deploy, then still finds the link and opens it as it would any other.
    /// The key is signed with a key derived from <c>JWT:Key</c>: rotating that key ends every key made
    /// this way, where a link found by its hash does not depend on it. This build never looks a key
    /// that holds <c>~</c> up by that hash (see <see cref="IsSigned"/>), so the stored hash is for a
    /// build that does not know signed keys and is not a second way in.
    /// </remarks>
    public static string Issue(ISignedLinkService links, SiteShareLink link, DateTimeOffset now)
    {
        var lifetime = link.ExpiresAt - now;
        var signed = links.Issue(Purpose, link.Id.ToString(), lifetime > TimeSpan.Zero ? lifetime : TimeSpan.FromSeconds(1));
        link.SignedLinkId = signed.TokenId;
        link.KeyHash = link.EntryId is null ? Hash(signed.Token) : EntryHash(signed.Token);
        return signed.Token;
    }

    /// <summary>
    /// Whether <paramref name="key"/> is in the signed form. A key made before keys were signed is
    /// base64url and never holds <c>~</c>. A signed key is checked as a signed link only: one the
    /// signed link service refuses (revoked there, run out, or signed under another <c>JWT:Key</c>)
    /// is refused, and is not tried as a hash.
    /// </summary>
    public static bool IsSigned(string? key) => key is not null && key.Contains('~');

    /// <summary>
    /// The active link a signed key names in the session's tenant, or null. Any scope, never a preview
    /// token. The signature, purpose and expiry are checked by the signed link service, which compares
    /// the signature in constant time; the row is then read for revocation and its own expiry, so a
    /// key for another tenant finds no row.
    /// </summary>
    public static async Task<SiteShareLink?> FindActiveSignedAsync(
        IQuerySession session, ISignedLinkService links, string? key, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || !IsSigned(key))
        {
            return null;
        }

        var result = await links.ValidateAsync(Purpose, key, ct);
        if (!result.Succeeded || !Guid.TryParse(result.Subject, out var id))
        {
            return null;
        }

        var link = await session.LoadAsync<SiteShareLink>(id, ct);
        return link is { Preview: false, RevokedAt: null } && link.ExpiresAt > now ? link : null;
    }

    /// <summary>
    /// The active link to the whole site for <paramref name="key"/>: as a signed link when it holds
    /// <c>~</c>, and otherwise by the stored hash of a key made before keys were signed. Never both.
    /// Null for an entry or page link.
    /// </summary>
    public static async Task<SiteShareLink?> FindActiveSiteLinkAsync(
        IQuerySession session, ISignedLinkService links, string? key, DateTimeOffset now, CancellationToken ct)
    {
        var link = IsSigned(key)
            ? await FindActiveSignedAsync(session, links, key, now, ct)
            : await FindActiveAsync(session, key, now, ct);
        return link is { EntryId: null, Preview: false } ? link : null;
    }

    /// <summary>
    /// The active link of any scope for <paramref name="key"/>, never a preview token: as a signed
    /// link when it holds <c>~</c>, and otherwise by the site hash and then the entry hash of a key
    /// made before keys were signed. Never both.
    /// </summary>
    public static async Task<SiteShareLink?> FindActiveAnyAsync(
        IQuerySession session, ISignedLinkService links, string? key, DateTimeOffset now, CancellationToken ct)
    {
        if (IsSigned(key))
        {
            return await FindActiveSignedAsync(session, links, key, now, ct);
        }

        var site = await FindActiveAsync(session, key, now, ct);
        var link = site is { EntryId: null } ? site : await FindActiveEntryAsync(session, key, now, ct);
        return link is { Preview: false } ? link : null;
    }

    /// <remarks>
    /// An unsalted fast hash is enough because the key is one the API generated, not something a person
    /// chose, so there is no dictionary to try it against. A key made before keys were signed is 32
    /// random bytes. A signed key holds a random token id and a 256 bit signature.
    /// </remarks>
    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>The hash an entry, page or preview link is stored under.</summary>
    /// <remarks>
    /// A different hash from a link to the site, so that a lookup by <see cref="Hash"/> cannot find
    /// one. That matters for a build from before entry links, running beside this one or rolled
    /// back to: its redeem finds a row by <see cref="Hash"/> and reads it as leave to show the
    /// whole held site, and it knows nothing of <see cref="SiteShareLink.EntryId"/>.
    ///
    /// The input is one 0xFF byte and then the key. No string encodes to UTF-8 holding 0xFF, so no
    /// value a caller can send hashes to this through <see cref="Hash"/>. A text prefix would not
    /// do: the caller would send the prefix with the key.
    /// </remarks>
    public static string EntryHash(string key)
    {
        var utf8 = Encoding.UTF8.GetBytes(key);
        var input = new byte[utf8.Length + 1];
        input[0] = 0xFF;
        utf8.CopyTo(input, 1);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    /// <summary>The active entry, page or preview link for <paramref name="key"/> in the session's tenant, or null.</summary>
    public static async Task<SiteShareLink?> FindActiveEntryAsync(IQuerySession session, string? key, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength)
        {
            return null;
        }

        var hash = EntryHash(key);
        return await session.Query<SiteShareLink>()
            .Where(l => l.KeyHash == hash && l.EntryId != null && l.RevokedAt == null && l.ExpiresAt > now)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The active link for <paramref name="key"/> in the session's tenant, looked up as a link to the
    /// site, or null. An entry, page or preview link is stored under <see cref="EntryHash"/> and is
    /// not found here.
    /// </summary>
    /// <remarks>
    /// Looked up by hash through the unique KeyHash index. The lookup is not constant time, and does
    /// not need to be: what it could leak is how much of a SHA-256 matched, which says nothing about
    /// a key the API generated, of either form. Only a key without a <c>~</c> is looked up here.
    /// </remarks>
    public static async Task<SiteShareLink?> FindActiveAsync(IQuerySession session, string? key, DateTimeOffset now, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength)
        {
            return null;
        }

        var hash = Hash(key);
        return await session.Query<SiteShareLink>()
            .Where(l => l.KeyHash == hash && l.RevokedAt == null && l.ExpiresAt > now)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The entry an entry or page link opens, projected for anonymous delivery, or null.
    /// </summary>
    /// <remarks>
    /// The link lifts the Published gate for this one entry and nothing else. The projection is the
    /// one every anonymous read goes through, so a type that is not publicly deliverable, an entry
    /// that is not Public and every field that is not Public stay closed. A reference is left as
    /// its id when the target is one delivery serves, and left out otherwise, as on the delivery
    /// routes: the link opens this entry, not the drafts it points at. A file field resolves as it
    /// does on the delivery routes, to a public file or to nothing.
    /// </remarks>
    public static async Task<barakoCMS.Features.Public.PublicContentResponse?> OpenEntryAsync(
        IQuerySession session,
        SiteShareLink link,
        CancellationToken ct,
        barakoCMS.Core.Interfaces.IFileStore? files = null)
    {
        if (link.EntryId is not { } entryId)
        {
            return null;
        }

        var entry = await session.LoadAsync<barakoCMS.Models.Content>(entryId, ct);
        if (entry is null)
        {
            return null;
        }

        var type = entry.ContentType;
        var definition = await session.Query<ContentTypeDefinition>().FirstOrDefaultAsync(d => d.Name == type, ct);
        var projected = barakoCMS.Features.Public.PublicDelivery.ToPublic(
            entry,
            definition,
            definition is null ? null : barakoCMS.Features.Public.PublicDelivery.SlugField(definition),
            allowUnpublished: true);

        if (projected is null || definition is null)
        {
            return projected;
        }

        var resolved = await barakoCMS.Features.Public.PublicFileFields.ResolveAsync([projected], definition, files, ct);
        return (await barakoCMS.Features.Public.PublicReferenceFields.FilterAsync(resolved, definition, session, ct))[0];
    }

    /// <summary>Records a redemption by patching LastUsedAt alone.</summary>
    /// <remarks>
    /// Storing the document read by redeem would write back every field as it was at the read, so a
    /// revoke landing between the read and this write would be undone.
    /// </remarks>
    public static void RecordUse(IDocumentSession session, SiteShareLink link, DateTimeOffset now) =>
        session.Patch<SiteShareLink>(link.Id).Set(x => x.LastUsedAt, now);

    public const string RedeemedAction = "site.share_link.redeemed";

    /// <summary>
    /// Records a redemption and its audit row in <paramref name="session"/>, for the caller to commit.
    /// <paramref name="via"/> names the route that took the key: <c>redeem</c> or <c>open</c>.
    /// </summary>
    /// <remarks>
    /// The row names the link by id, never by key or hash, and the caller by address only: whoever
    /// holds a key has no account.
    /// </remarks>
    public static async Task RecordRedeemAsync(
        IDocumentSession session, SiteShareLink link, string via, DateTimeOffset now, HttpContext http, CancellationToken ct)
    {
        RecordUse(session, link, now);

        var metadata = new Dictionary<string, object>
        {
            ["label"] = link.Label,
            ["scope"] = ShareLinkScope.Of(link),
            ["via"] = via,
        };
        if (link.EntryId is { } entryId)
        {
            metadata["entryId"] = entryId.ToString();
        }

        await AuditLog.RecordAsync(
            session,
            http.RequestServices.GetRequiredService<TenantContext>().Slug,
            RedeemedAction,
            actorUserId: null,
            actorUsername: null,
            targetType: nameof(SiteShareLink),
            targetId: link.Id.ToString(),
            metadata: metadata,
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(http).IpAddress,
            ct: ct);
    }

    /// <summary>Revokes by patching RevokedAt alone, so a redeem landing after the load keeps its LastUsedAt.</summary>
    public static void Revoke(IDocumentSession session, SiteShareLink link, DateTimeOffset now)
    {
        link.RevokedAt = now;
        session.Patch<SiteShareLink>(link.Id).Set(x => x.RevokedAt, now);
    }

    /// <summary>
    /// Revokes the signed link behind a row, when it has one. The session commits what it holds, the
    /// row's patch and audit row among it, so call this after both are queued.
    /// </summary>
    public static Task RevokeSignedAsync(ISignedLinkService links, SiteShareLink link, CancellationToken ct) =>
        link.SignedLinkId is { } id ? links.RevokeAsync(id, ct) : Task.CompletedTask;

    /// <summary>Whether the caller may manage share links: update permission on the site type.</summary>
    public static async Task<bool> MayManageAsync(
        IQuerySession session, IPermissionResolver permissions, System.Security.Claims.ClaimsPrincipal principal, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirst("UserId")?.Value, out var userId))
        {
            return false;
        }

        var user = await session.LoadAsync<User>(userId, ct);
        return user is not null && await permissions.CanPerformActionAsync(user, SiteType, "update", null, ct);
    }
}

internal sealed class ShareLinkResponse
{
    public Guid Id { get; init; }
    public string Label { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public string? CreatedBy { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary><c>site</c>, <c>entry</c> or <c>page</c>.</summary>
    public string Scope { get; init; } = ShareLinkScope.Site;

    /// <summary>The path a page link was created for. Null for the other scopes.</summary>
    public string? Path { get; init; }

    public static ShareLinkResponse From(SiteShareLink l) => new()
    {
        Id = l.Id,
        Label = l.Label,
        CreatedAt = l.CreatedAt,
        CreatedBy = l.CreatedBy,
        ExpiresAt = l.ExpiresAt,
        RevokedAt = l.RevokedAt,
        LastUsedAt = l.LastUsedAt,
        Scope = ShareLinkScope.Of(l),
        Path = l.Path,
    };
}

/// <summary>A page of share links, with the rule a console needs before it offers an expiry.</summary>
internal sealed class ShareLinkListResponse : PaginatedResponse<ShareLinkResponse>
{
    /// <summary>
    /// The longest expiry create accepts, in whole days from now. On the page rather than on each
    /// link, so it is there when the tenant has no links yet.
    /// </summary>
    public int MaxExpiryDays { get; init; }
}

internal sealed class CreateShareLinkRequest
{
    public string Label { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAt { get; set; }
}

internal sealed class CreateShareLinkValidator : Validator<CreateShareLinkRequest>
{
    public CreateShareLinkValidator()
    {
        RuleFor(x => x.Label).NotEmpty().MaximumLength(ShareLinkKeys.MaxLabelLength);

        // A minute of slack past the maximum, so a client that asks for the reported maximum from now
        // is not refused because its clock runs a little ahead of this one. The time the request takes
        // only helps: the comparison moves later with it.
        RuleFor(x => x.ExpiresAt!.Value)
            .Must(e => e > DateTimeOffset.UtcNow)
            .WithMessage("expiresAt must be in the future.")
            .Must(e => e <= DateTimeOffset.UtcNow.Add(ShareLinkKeys.MaxLifetime).AddMinutes(1))
            .WithMessage($"expiresAt can be at most {ShareLinkKeys.MaxExpiryDays} days away.")
            .OverridePropertyName(nameof(CreateShareLinkRequest.ExpiresAt))
            .When(x => x.ExpiresAt.HasValue);
    }
}

internal sealed class CreateShareLinkResponse
{
    public Guid Id { get; init; }
    public string Label { get; init; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The key, in this response and nowhere else.</summary>
    public string Key { get; init; } = string.Empty;
}

/// <summary>POST /api/site/share-links: create a link and return its key once.</summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal sealed class CreateShareLinkEndpoint(
    IDocumentSession session,
    IPermissionResolver permissions,
    ISignedLinkService links,
    TenantContext tenant) : Endpoint<CreateShareLinkRequest, CreateShareLinkResponse>
{
    public override void Configure()
    {
        Post("/api/site/share-links");
        Claims("UserId");
    }

    public override async Task HandleAsync(CreateShareLinkRequest req, CancellationToken ct)
    {
        if (!await ShareLinkKeys.MayManageAsync(session, permissions, User, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var active = await session.Query<SiteShareLink>()
            .CountAsync(l => l.EntryId == null && l.RevokedAt == null && l.ExpiresAt > now, ct);
        if (active >= ShareLinkKeys.MaxActive)
        {
            AddError($"This site already has {ShareLinkKeys.MaxActive} active share links. Revoke one first.");
            await Send.ErrorsAsync(409, ct);
            return;
        }

        var link = new SiteShareLink
        {
            Id = Guid.NewGuid(),
            Label = req.Label.Trim(),
            CreatedAt = now,
            CreatedBy = User.FindFirst("Username")?.Value,
            ExpiresAt = req.ExpiresAt?.ToUniversalTime() ?? now.Add(ShareLinkKeys.DefaultLifetime),
        };
        var key = ShareLinkKeys.Issue(links, link, now);
        session.Store(link);

        Guid.TryParse(User.FindFirst("UserId")?.Value, out var actorId);
        await AuditLog.RecordAsync(session, tenant.Slug, "site.share_link.created", actorId,
            User.FindFirst("Username")?.Value, targetType: nameof(SiteShareLink), targetId: link.Id.ToString(),
            metadata: new Dictionary<string, object>
            {
                ["label"] = link.Label,
                ["expiresAt"] = link.ExpiresAt.ToString("O"),
            }, ct: ct);

        await session.SaveChangesAsync(ct);

        HttpContext.Response.Headers.CacheControl = "no-store";
        await Send.ResponseAsync(new CreateShareLinkResponse
        {
            Id = link.Id,
            Label = link.Label,
            ExpiresAt = link.ExpiresAt,
            CreatedAt = link.CreatedAt,
            Key = key,
        }, 201, ct);
    }
}

/// <summary>GET /api/site/share-links: the tenant's links, newest first, without keys or hashes.</summary>
internal sealed class ListShareLinksEndpoint(
    IQuerySession session,
    IPermissionResolver permissions) : Endpoint<PaginatedRequest, ShareLinkListResponse>
{
    public override void Configure()
    {
        Get("/api/site/share-links");
        Claims("UserId");
    }

    public override async Task HandleAsync(PaginatedRequest req, CancellationToken ct)
    {
        if (!await ShareLinkKeys.MayManageAsync(session, permissions, User, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var total = await session.Query<SiteShareLink>().Where(l => l.EntryId == null).CountAsync(ct);
        var page = await session.Query<SiteShareLink>()
            .Where(l => l.EntryId == null)
            .OrderByDescending(l => l.CreatedAt)
            .ThenBy(l => l.Id)
            .Skip(req.Skip)
            .Take(req.Take)
            .ToListAsync(ct);

        await Send.OkAsync(new ShareLinkListResponse
        {
            Items = page.Select(ShareLinkResponse.From).ToList(),
            Page = req.Page,
            PageSize = req.PageSize,
            TotalItems = total,
            MaxExpiryDays = ShareLinkKeys.MaxExpiryDays,
        }, ct);
    }
}

/// <summary>DELETE /api/site/share-links/{id}: revoke a link. Revoking twice is still 204.</summary>
internal sealed class RevokeShareLinkEndpoint(
    IDocumentSession session,
    IPermissionResolver permissions,
    ISignedLinkService links,
    TenantContext tenant) : EndpointWithoutRequest
{
    public override void Configure()
    {
        Delete("/api/site/share-links/{id}");
        Claims("UserId");
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        if (!await ShareLinkKeys.MayManageAsync(session, permissions, User, ct))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var link = Guid.TryParse(Route<string>("id"), out var id)
            ? await session.LoadAsync<SiteShareLink>(id, ct)
            : null;

        // An entry's links are revoked through the entry, by whoever may update that entry.
        if (link is null || link.EntryId is not null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        if (link.RevokedAt is null)
        {
            ShareLinkKeys.Revoke(session, link, DateTimeOffset.UtcNow);

            Guid.TryParse(User.FindFirst("UserId")?.Value, out var actorId);
            await AuditLog.RecordAsync(session, tenant.Slug, "site.share_link.revoked", actorId,
                User.FindFirst("Username")?.Value, targetType: nameof(SiteShareLink), targetId: link.Id.ToString(),
                metadata: new Dictionary<string, object> { ["label"] = link.Label }, ct: ct);

            await ShareLinkKeys.RevokeSignedAsync(links, link, ct);
            await session.SaveChangesAsync(ct);
        }

        await Send.NoContentAsync(ct);
    }
}

internal sealed class RedeemShareLinkRequest
{
    public string? Key { get; set; }
}

internal sealed class RedeemShareLinkResponse
{
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>POST /api/public/site/share-links/redeem: is this key a live link to the whole site for the resolved tenant.</summary>
/// <remarks>
/// 200 or 404 and nothing else. A wrong key, an expired or revoked link, another tenant's key and a
/// key that opens one entry all answer the same 404, so the route says nothing about which links
/// exist. An entry or page key has to be refused here: a frontend reads this 200 as leave to show
/// the whole held site.
/// </remarks>
internal sealed class RedeemShareLinkEndpoint(
    IDocumentSession session,
    ISignedLinkService links) : Endpoint<RedeemShareLinkRequest, RedeemShareLinkResponse>
{
    public override void Configure()
    {
        Post("/api/public/site/share-links/redeem");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting(RateLimitSetup.SiteSharePolicy));
    }

    public override async Task HandleAsync(RedeemShareLinkRequest req, CancellationToken ct)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";

        var now = DateTimeOffset.UtcNow;
        var link = await ShareLinkKeys.FindActiveSiteLinkAsync(session, links, req.Key, now, ct);
        if (link is null)
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        await ShareLinkKeys.RecordRedeemAsync(session, link, "redeem", now, HttpContext, ct);
        await session.SaveChangesAsync(ct);

        await Send.OkAsync(new RedeemShareLinkResponse { ExpiresAt = link.ExpiresAt }, ct);
    }
}
