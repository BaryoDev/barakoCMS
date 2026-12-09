using FastEndpoints;
using Marten;
using barakoCMS.Core.Interfaces;
using barakoCMS.Infrastructure;
using barakoCMS.Models;

namespace barakoCMS.Features.Auth.Otp;

internal class OtpRequest
{
    public string Email { get; set; } = string.Empty;
}

internal class OtpRequestResponse
{
    public string Message { get; set; } = string.Empty;
}

/// <summary>
/// POST /api/auth/otp/request — email a 6-digit sign-in code to a registered user.
/// Always responds 200 with the same message so callers can't probe which emails exist.
/// </summary>
/// <remarks>
/// A tenant that does not allow sign-in codes answers 403 to everybody, before any address is read.
/// Outside Development it answers 503 to everybody when only the mock email service is registered,
/// since nothing would be sent. The check runs before any address is read.
/// The code a password sign-in sends to approve a new device does not come through here, so it
/// still works on such a tenant.
/// </remarks>
internal class RequestEndpoint(
    IDocumentSession session,
    IOtpService otp,
    IEmailService emailService,
    IHostEnvironment env,
    barakoCMS.Infrastructure.Multitenancy.TenantContext tenant) : Endpoint<OtpRequest, OtpRequestResponse>
{
    public override void Configure()
    {
        Post("/api/auth/otp/request");
        AllowAnonymous();
        Options(x => x.RequireRateLimiting("auth")); // RateLimiting:Auth, per client IP or per renderer visitor
    }

    public override async Task HandleAsync(OtpRequest req, CancellationToken ct)
    {
        if (!await barakoCMS.Infrastructure.Auth.TenantSignIn.AllowsAsync(session, tenant.Slug, TenantSignInPolicy.Otp, ct))
        {
            ThrowError(barakoCMS.Infrastructure.Auth.TenantSignIn.RefusedMessage(TenantSignInPolicy.Otp), 403);
            return;
        }

        // Same answer for every caller, so it comes before any address is read or looked up.
        if (barakoCMS.Features.Settings.Email.EmailProvider.CannotSendCodes(emailService, env))
        {
            ThrowError(barakoCMS.Features.Settings.Email.EmailProvider.NoProviderMessage, 503);
            return;
        }

        var email = (req.Email ?? string.Empty).Trim().ToLowerInvariant();
        var ok = new OtpRequestResponse { Message = "If that email is registered, a sign-in code has been sent." };

        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
        {
            await Send.ResponseAsync(ok, cancellation: ct);
            return;
        }

        var user = await session.Query<User>()
            .Where(u => u.NormalizedEmail == email && u.BlockedAt == null)
            .FirstOrDefaultAsync(ct);
        if (user == null)
        {
            // Same response, and comparable work: the known branch hashes a code and writes a row,
            // so this one does the hash and the lookup of outstanding codes, and neither sends
            // inline. The write itself is the one step it skips.
            _ = BCrypt.Net.BCrypt.HashPassword(Guid.NewGuid().ToString("N"));
            _ = await session.Query<OtpCode>().Where(o => o.Email == email && !o.Consumed).ToListAsync(ct);
            await Send.ResponseAsync(ok, cancellation: ct);
            return;
        }

        // The result is deliberately not reflected in the response here, and that is not the same
        // oversight this endpoint's sibling had. This route answers identically whether the account
        // exists, on purpose, so reporting a send failure would tell an unauthenticated caller that
        // the address is real. Enumeration protection outranks the better error message on a route
        // anybody can call. The failure is logged at Error inside the service.
        //
        // The device approval path in Features/Auth/Login is different: the caller has already
        // proved the password, so there is nothing left to enumerate and it does report the failure.
        _ = await otp.QueueCodeAsync(user.Email, DeviceContext.From(HttpContext), ct);
        await Send.ResponseAsync(ok, cancellation: ct);
    }
}
