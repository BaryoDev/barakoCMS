using barakoCMS.Infrastructure.Audit;
using barakoCMS.Infrastructure.Auth;
using barakoCMS.Infrastructure.Auth.Mfa;
using barakoCMS.Infrastructure.Auth.Passkeys;
using barakoCMS.Infrastructure.Multitenancy;
using barakoCMS.Models;
using FastEndpoints;
using Marten;

namespace barakoCMS.Features.Auth.Passkeys.Delete;

internal class Request
{
    public Guid Id { get; set; }

    /// <summary>
    /// The account's password, in a JSON body, for an account that has one and no MFA. The same proof
    /// as adding a passkey: an account with MFA sends a step-up token in <c>X-Step-Up</c> instead, and
    /// one with neither must have signed in a few minutes ago.
    /// </summary>
    public string? CurrentPassword { get; set; }
}

/// <summary>
/// DELETE /api/auth/passkeys/{id}: remove one of the signed-in user's own passkeys. The caller proves
/// they are the owner first, as when adding one (see <see cref="PasskeyProof"/>), so a stolen access
/// token cannot take the owner's passkeys away. Another user's passkey, and one in another tenant,
/// answers 404 like one that does not exist.
/// </summary>
[barakoCMS.Infrastructure.Filters.NoIdempotentReplay]
internal class Endpoint(
    IDocumentSession session,
    TenantContext tenant,
    IConfiguration config,
    PasskeyProof proof,
    barakoCMS.Core.Interfaces.IEmailService email,
    ILogger<Endpoint> logger) : Endpoint<Request>
{
    internal const string RefusedAction = "auth.passkey.deletion_refused";

    public override void Configure()
    {
        Delete("/api/auth/passkeys/{id}");
        Claims("UserId");
        Options(x => x.RequireRateLimiting(barakoCMS.Infrastructure.Security.RateLimitSetup.AuthPolicy));
        Description(b => b
            .Produces(204)
            .Produces(401)
            .Produces(403)
            .Produces(404));
    }

    public override async Task HandleAsync(Request req, CancellationToken ct)
    {
        var slug = TenantSlugs.Normalise(tenant.Slug);
        var user = await PasskeyCaller.LoadAsync(session, User, slug, ct);
        if (user is null)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var proven = await proof.CheckAsync(HttpContext, user, req.CurrentPassword, slug, RefusedAction, ct);
        if (!proven.Proven)
        {
            if (proven.NeedsStepUp)
            {
                HttpContext.Response.Headers[StepUp.RequiredHeader] = "true";
            }

            ThrowError(proven.Message, 403);
            return;
        }

        var row = await session.LoadAsync<PasskeyCredential>(req.Id, ct);
        if (row is null || row.UserId != user.Id || !string.Equals(row.TenantSlug, slug, StringComparison.Ordinal))
        {
            await Send.NotFoundAsync(ct);
            return;
        }

        session.Delete(row);
        await AuditLog.RecordAsync(session, slug, "auth.passkey.deleted", user.Id, user.Username,
            targetType: nameof(PasskeyCredential), targetId: row.Id.ToString(),
            ipAddress: barakoCMS.Infrastructure.DeviceContext.From(HttpContext).IpAddress, ct: ct);
        await session.SaveChangesAsync(ct);

        await PasskeyNotice.SendAsync(email, config, logger, user, added: false, row.Name, ct);
        await Send.NoContentAsync(ct);
    }
}
