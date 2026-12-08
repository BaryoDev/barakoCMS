using System.Net;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.MagicLink.Confirm;

/// <summary>
/// GET /api/auth/magic-link/confirm: the page the emailed link opens. It shows a confirm button and
/// changes nothing. Mail scanners and link previews fetch links with GET, so a GET that signed
/// somebody in, or spent the link, would let them do it for the user. A tenant that refuses links
/// answers 200 with a page that says so, and no button.
/// </summary>
internal class PageEndpoint(IQuerySession session, TenantContext tenant) : Endpoint<MagicLinkConfirmRequest>
{
    public override void Configure()
    {
        Get("/api/auth/magic-link/confirm");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("auth"));
    }

    public override async Task HandleAsync(MagicLinkConfirmRequest req, CancellationToken ct)
    {
        // The refusal never reads the token, so it is the same page for any link.
        var body = await TenantSignIn.AllowsMagicLinkAsync(session, tenant.Slug, ct)
            ? "<form method=\"post\" action=\"/api/auth/magic-link/confirm\">"
              + $"<input type=\"hidden\" name=\"token\" value=\"{WebUtility.HtmlEncode(req.Token ?? string.Empty)}\">"
              + "<p>Confirm that you want to sign in.</p>"
              + "<button type=\"submit\">Sign in</button></form>"
            : "<p>This site does not accept sign-in links.</p>";

        var html =
            "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"referrer\" content=\"no-referrer\">"
          + $"<title>Sign in</title></head><body>{body}</body></html>";

        HttpContext.Response.Headers.CacheControl = "no-store";
        HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        await Send.StringAsync(html, 200, "text/html", ct);
    }
}
